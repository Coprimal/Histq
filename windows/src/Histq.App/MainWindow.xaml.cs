using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
#if HISTQ_QA
using Histq.App.Graph;
#endif
using Histq.App.Onboarding;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Terminal;
using Histq.App.Theme;
using Histq.App.Welcome;
using Histq.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;

namespace Histq.App;

/// <summary>
/// The main window: Mica (BaseAlt) where supported, else DesktopAcrylic, else a solid WindowBaseColor (macOS WindowGlass
/// base, Theme/Palette.xaml).
/// The content extends into a 48 epx title bar that is the tab row (design header-and-tab-row.md §1, layout B; Shell/
/// TitleBar, with the app menu); the page sheet under it is joined to the selected tab (§3.2), with the command bar
/// (Shell/CommandBar) on top and the selected tab's content (<see cref="TabContentHost"/>) under it; the 30 epx footer
/// is the gap under the sheet; toasts (<see cref="ToastHost"/>) show at its bottom right. One window's tabs are a
/// <see cref="WindowTabs"/>, changed only through <see cref="Apply"/>, which brings the title bar's tab row
/// (<see cref="TabStrip"/>) in line with them. With the tab position Left (design §4, <see cref="TabPositions"/>) the
/// title bar holds only the logo and the caption buttons, the tabs show in the vertical panel
/// (<see cref="VerticalTabsPanel"/>) left of the sheet, and its selected row joins the sheet's left edge. View › Move
/// Tabs to the Left / Top switches every window at once (<see cref="SetTabPosition"/>). The selected tab on top has a
/// soft shadow around it, outside its shape only (<see cref="UpdateTabShadow"/>, 697ef67).
/// </summary>
public sealed partial class MainWindow : Window
{
    /// <summary>The entry assembly's informational version without its +commit suffix (the build's Version).</summary>
    private static string Version { get; } =
        (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "0.0.0").Split('+')[0];

    /// <summary>A saved frame smaller than this (physical pixels) is not restored.</summary>
    private const int MinRestoredWidth = 400;
    private const int MinRestoredHeight = 300;

    /// <summary>The app's windows: the app menu's and the command bar's actions go through it.</summary>
    internal WindowManager Manager { get; }

    /// <summary>This window's tabs; change them only through <see cref="Apply"/>.</summary>
    internal WindowTabs Tabs { get; }

    /// <summary>This window's tabs' terminals (their shells and drawers); its close ends them.</summary>
    internal WindowTerminals Terminals { get; }

    /// <summary>The command bar: the Repository commands' keys run through its buttons
    /// (<see cref="Shell.CommandBar.RunRepoCommand"/>).</summary>
    internal Shell.CommandBar CommandBar => AppCommandBar;

    /// <summary>The window in the Window menu: its selected tab's title.</summary>
    internal string MenuTitle => Tabs.SelectedIndex is { } index ? DisplayText.Sanitize(Tabs.Tabs[index].Title) : "Histq";

    /// <summary>The window as Move Tab to Window › lists it (TabMenu.windowTitle): its selected tab's title, then its
    /// workspace's name or "Untitled", sanitized.</summary>
    internal string MoveTitle =>
        (Tabs.SelectedIndex is { } index ? DisplayText.Sanitize(Tabs.Tabs[index].Title) : "New Tab") + " \u2014 "
        + (Workspace is { } workspace ? DisplayText.Sanitize(workspace.Name) : "Untitled");

    /// <summary>The workspace the window belongs to; null for an Untitled window. Setting it shows its label in the
    /// command bar.</summary>
    internal WorkspaceDocument? Workspace
    {
        get => _workspace;
        set
        {
            _workspace = value;
            ShowWorkspace();
        }
    }

    /// <summary>The window's id in its workspace file: the file's on restore, else a new one. Stable while it is open.</summary>
    internal Guid WindowId { get; set; } = Guid.NewGuid();

    /// <summary>The window's place in the order the windows opened (a workspace's windows that are not in its file yet
    /// are written in this order).</summary>
    internal long Sequence { get; init; }

    /// <summary>The window's handle (a tab dropped on it is found by the window under the pointer).</summary>
    internal nint Handle => WindowNative.GetWindowHandle(this);

    /// <summary>The tabs or the frame changed: the session is saved (<see cref="WindowManager"/>).</summary>
    internal event EventHandler? StateChanged;

    /// <summary>The onboarding running over this window (the Mac's WindowModel.onboarding); null when none. Set only by
    /// <see cref="WindowManager.StartOnboarding"/> and <see cref="WindowManager.EndOnboarding"/>; the window hosts its
    /// card over the content (task 2.2) while it is set. UI thread.</summary>
    internal OnboardingModel? Onboarding
    {
        get => _onboarding;
        set
        {
            if (ReferenceEquals(_onboarding, value))
                return;
            _onboarding = value;
            OnboardingChanged?.Invoke();
        }
    }

    /// <summary><see cref="Onboarding"/> started or ended. UI thread.</summary>
    internal event Action? OnboardingChanged;

    private OnboardingModel? _onboarding;

    /// <summary>The onboarding's card over the window while <see cref="Onboarding"/> is set and the tour's spotlight
    /// does not show; null otherwise.</summary>
    private OnboardingCard? _onboardingCard;

    /// <summary>The tour's spotlight, made on first use (<see cref="Spotlight"/>); in RootGrid only while it shows.</summary>
    private SpotlightLayer? _spotlight;

    /// <summary>The last element of the window's content (the title bar's excluded) that had the keyboard focus while
    /// the window was active and not minimized: what a restore gives the keys back to (<see cref="FollowFocus"/>).
    /// Held weakly, so a closed tab's control is not kept.</summary>
    private WeakReference<FrameworkElement>? _lastFocus;

    /// <summary>The presenter's state as last seen in AppWindow.Changed: minimized.</summary>
    private bool _minimized;

    /// <summary>The window is the active one (its last Activated was not Deactivated).</summary>
    private bool _active;

    /// <summary>The window was minimized and the keyboard focus is not given back yet: it is once the window is
    /// restored and activated from the keyboard or the taskbar; a click into the window drops it.</summary>
    private bool _focusOnRestore;

    /// <summary>The window closed (its Closed ran): the focus handlers do nothing from then on, as WinUI still raises
    /// Activated (Deactivated) after the close, when reading Content throws.</summary>
    private bool _closed;

    /// <summary>Where the tabs show: the app's position as the window opens (<see cref="WindowManager.CurrentTabPosition"/>),
    /// then each switch (<see cref="SetTabPosition"/>). Only the view it names is synced.</summary>
    private TabPosition _tabPosition;

    // The inputs SheetPath was last built from, so a layout pass that changed nothing does not rebuild it.
    private Rect _sheetRect;
    private Rect? _sheetTab;
    private bool _sheetBuilt;

    /// <summary>The selected tab's shadow (TabStripMetrics.selectedShadowRadius in App/Window/TabStrip.swift at d4ecc67,
    /// 697ef67): a Gaussian of this standard deviation (SwiftUI's shadow radius).</summary>
    private const float TabShadowRadius = 5;

    /// <summary>How far the shadow's canvas reaches past the tab's sides and top (SelectedTabShadow's reach): wider than
    /// the shadow, so nothing cuts it on a straight line.</summary>
    private const float TabShadowReach = 3 * TabShadowRadius;

    /// <summary>Palette.selectedTabShadow (GlassStyle.swift at d4ecc67): black at 0.45.</summary>
    private static readonly Windows.UI.Color TabShadowColor = Windows.UI.Color.FromArgb(115, 0, 0, 0);

    /// <summary>The selected tab's shadow, behind the sheet (RootGrid's first child), moved by
    /// <see cref="_tabShadowPlace"/>; made on first use. The tab's size it was drawn for (null: hidden).</summary>
    private CanvasControl? _tabShadow;
    private readonly TranslateTransform _tabShadowPlace = new();
    private Size? _tabShadowSize;

    /// <summary>The window's icon (the exe's own, Assets\Histq.ico), read once for every window; null when it could
    /// not be read.</summary>
    private static IconId? s_icon;
    private static bool s_iconRead;

    /// <summary>The window's last frame in the normal (not minimized or maximized) state, in physical screen pixels:
    /// what the session saves, read without touching a closing window.</summary>
    private RectInt32 _frame;

    private WorkspaceDocument? _workspace;

    /// <summary>The close was asked about already (<see cref="CloseConfirmed"/>): AppWindow.Closing lets it
    /// through.</summary>
    private bool _closeConfirmed;

    // The footer's running status: the session it follows (the selected tab's), the ring's SpinnerDelay timer and the
    // title's pulse (made once, in AttachRunningStatus).
    private RepoTabSession? _runningSession;
    private DispatcherQueueTimer? _runningSpinnerTimer;
    private Storyboard? _runningPulse;

#if HISTQ_QA
    private GraphCanvas? _qaGraph;

    /// <summary>
    /// The commit graph the spike harness sets its rows in and drives: made on first use and shown in place of the
    /// selected tab's content (the graph is the tab content of a spike run).
    /// </summary>
    internal GraphCanvas GraphCanvas => _qaGraph ??= ContentHost.ShowQaContent(NewQaGraph());

    /// <summary>
    /// QA bisect switch of the spike harness's scroll probe, kept for its flags: the sheet follows sizes and the
    /// selected tab's geometry only, never RootGrid.LayoutUpdated (M11 phase 9), so it changes nothing now.
    /// </summary>
    internal bool QaNoSheetLayoutHook { get; set; }

    /// <summary>QA counters, reset and read by the spike harness around the scroll probe.</summary>
    internal int QaLayoutUpdatedCount { get; set; }

    /// <summary><see cref="UpdateSheet"/> calls that ran past its early return (the sheet was rebuilt).</summary>
    internal int QaSheetUpdateCount { get; set; }

    /// <summary>TransformToVisual calls made by this window for the selected tab's bounds (the joined sheet).</summary>
    internal int QaTransformToVisualCount { get; set; }
#endif

    /// <param name="manager">The app's windows.</param>
    /// <param name="tabs">The window's tabs; the caller restores them through <see cref="Apply"/>.</param>
    /// <param name="saved">The saved window whose frame it takes, when that frame fits on a display; null for a new
    /// window.</param>
    internal MainWindow(WindowManager manager, WindowTabs tabs, SavedWindow? saved)
    {
        Manager = manager;
        Tabs = tabs;
        InitializeComponent();
        // Before the first Apply, whose Sync reconciles it.
        Terminals = new WindowTerminals(this);
        FollowFocus();
        Title = "Histq";
        // Settings › General › Notifications, read off the UI thread (once for every window).
        ToastHost.FollowLevel(manager.Preferences);

        // In the constructor, so the system title bar never shows first. Tall needs ExtendsContentIntoTitleBar first.
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        StyleCaptionButtons(AppWindow.TitleBar);
        SetWindowIcon();

        // The app menu's shortcuts, Alt and F10 on the root, so they work wherever the focus is.
        AppTitleBar.Attach(this, RootGrid);
        AppCommandBar.Attach(this);
        ContentHost.Attach(this);
        // A Welcome tab's clone goes with the window (after the host, which stops the pages).
        Closed += (_, _) => StopWelcomes(_welcomes.Keys.ToList());

        // Apply rebuilds the joined sheet in the same input event, so it moves in the same frame as the tab highlight;
        // the strip's scroll, selection slide steps and moves in the window (its GeometryChanged) and the sizes it
        // stands in (SizeChanged below) catch the rest.
        AppTitleBar.TabStrip.GeometryChanged += (_, _) => UpdateSheet();
        // Attached and hooked once, whatever the position: a switch only shows or hides it.
        VerticalTabs.Attach(this);
        // The list's scroll moves the selected row (no layout pass): the joined sheet follows it.
        VerticalTabs.GeometryChanged += (_, _) => UpdateSheet();
        _tabPosition = manager.CurrentTabPosition;
        if (_tabPosition == TabPosition.Left)
            ShowTabPosition();
        // The window's size and the title bar's and footer's heights, each once per change: never on every layout pass
        // of the window (each graph scroll frame), as RootGrid.LayoutUpdated did (the M0–M2 carry-over).
        RootGrid.SizeChanged += (_, _) => UpdateSheet();
        AppTitleBar.SizeChanged += (_, _) => UpdateSheet();
        Footer.SizeChanged += (_, _) => UpdateSheet();
#if HISTQ_QA
        // Counted for the spike harness's scroll probe only.
        RootGrid.LayoutUpdated += (_, _) => QaLayoutUpdatedCount++;
#endif

        if (MicaController.IsSupported())
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        else if (DesktopAcrylicController.IsSupported())
            SystemBackdrop = new DesktopAcrylicBackdrop();
        else
            RootGrid.Background = PaletteResources.Brush("WindowBaseBrush");

        VersionText.Text = $"v{Version}";
        AttachRunningStatus();
        AttachActivityLog();
        OnboardingChanged += ShowOnboardingCard;
        // The Mac's didBecomeActive (6830fd9): the shown tab reloads its stale code host lists, so a pull request opened
        // in the browser gets its graph chip, also with the PRs tab hidden. The store's StaleAfter bounds it (a switch
        // between Histq's own windows activates one too); its reads run off the UI thread.
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                ContentHost.SelectedSession?.RefreshHostingIfStale();
        };

        if (saved is not null)
            RestoreFrame(saved);
        _frame = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
    }

    /// <summary>Closes the window now: its close was asked about already (<see cref="WindowManager.TryCloseWindowAsync"/>,
    /// File › Exit, Close Workspace), so AppWindow.Closing does not ask again.</summary>
    internal void CloseConfirmed()
    {
        _closeConfirmed = true;
        try
        {
            Close();
        }
        catch
        {
            // The window stays open: its next close asks again.
            _closeConfirmed = false;
            throw;
        }
    }

    /// <summary>The title-bar close, Alt+F4 or the taskbar's Close: with unsaved editor text in a tab it is cancelled and
    /// asks first (<see cref="WindowManager.TryCloseWindowAsync"/>, which closes the window once none cancels); under
    /// the onboarding it is cancelled too, and closes once the onboarding ended and its demo is removed (the same call);
    /// else it closes at once, as before.</summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed || (Onboarding is null && !Manager.AsksBeforeClosing(this)))
            return;
        args.Cancel = true;
        _ = Manager.TryCloseWindowAsync(this);
    }

    /// <summary>
    /// Runs <paramref name="change"/> on the tabs, then brings the content, the command bar and the footer in line with
    /// them (the tab's content swaps in this call, so in the same frame) and saves the session.
    /// </summary>
    internal void Apply(Action<WindowTabs> change)
    {
        change(Tabs);
        if (_tabPosition == TabPosition.Left)
            VerticalTabs.Sync(Tabs);
        else
            AppTitleBar.TabStrip.Sync(Tabs);
        ContentHost.Sync(Tabs);
        // After the host unmounted a closed tab's page: WindowTabs raises no removal event.
        PruneWelcomes();
        AppCommandBar.Update();
        UpdateFooter();
        UpdateSheet();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Where the window's tabs show now.</summary>
    internal TabPosition TabPosition => _tabPosition;

    /// <summary>
    /// View › Move Tabs to the Left / Top (<see cref="WindowManager.SetTabPosition"/>): the tabs swap between the title
    /// bar's strip and the vertical panel at once, the selection kept. The view now shown is synced (the other was not
    /// while hidden) and the joined sheet is built anew.
    /// </summary>
    internal void SetTabPosition(TabPosition position)
    {
        if (position == _tabPosition)
            return;
        _tabPosition = position;
        ShowTabPosition();
        if (position == TabPosition.Left)
        {
            VerticalTabs.RevealOnNextSync();
            VerticalTabs.Sync(Tabs);
        }
        else
        {
            // Shown first (ShowTabPosition), so its layout and Passthrough rects follow this sync; not synced while
            // hidden, so it puts the selected tab in place without a slide from a stale one.
            AppTitleBar.TabStrip.RevealOnNextSync();
            AppTitleBar.TabStrip.Sync(Tabs);
        }

        _sheetBuilt = false;
        UpdateSheet();
    }

    /// <summary>Shows the view of <see cref="_tabPosition"/>: the title bar with or without its strip, the vertical
    /// panel or not, and the sheet's leading edge beside it.</summary>
    private void ShowTabPosition()
    {
        bool left = _tabPosition == TabPosition.Left;
        AppTitleBar.SetTabsOnLeft(left);
        VerticalTabs.Visibility = left ? Visibility.Visible : Visibility.Collapsed;
        double inset = SheetTabShape.SheetInset;
        SheetArea.Margin = new Thickness(inset + (left ? VerticalTabs.Width : 0), 0, inset, 0);
    }

    /// <summary>Shows a failure toast at the window's bottom right (a refused tab move, a session not saved), titled as
    /// given.</summary>
    internal void ShowToast(string title, string? detail) => Toasts.Show(title, detail);

    /// <summary>Shows a toast of <paramref name="kind"/> (<see cref="ToastHost.Show(ToastKind, string, string?, string?,
    /// ToastAction?, object?, string?, ToastAskAI?)"/>): a failure's hint as <paramref name="detail"/> and git's whole redacted
    /// <paramref name="message"/> behind its Copy button; <paramref name="owner"/>'s cards lose their action and Ask
    /// AI with <see cref="ReleaseToasts"/>; a failure's <paramref name="askAI"/> is its Ask AI.</summary>
    internal void ShowToast(
        ToastKind kind, string title, string? detail, string? message, ToastAction? action = null, object? owner = null,
        ToastAskAI? askAI = null) =>
        Toasts.Show(kind, title, detail, message, action, owner, askAI: askAI);

    /// <summary>The toasts of <paramref name="owner"/> (a tab's layout that closed or was unmounted) stay, without
    /// their action and Ask AI (<see cref="ToastHost.ReleaseOwned"/>). UI thread.</summary>
    internal void ReleaseToasts(object owner) => Toasts.ReleaseOwned(owner);

    /// <summary>
    /// Shows a fetch's failure toast (<paramref name="title"/>, its hint <paramref name="detail"/>, git's
    /// <paramref name="message"/>) whose unknown host key can be trusted: its "Trust Host…" action opens
    /// <see cref="TrustHostDialog"/> over this window (the card stays while another dialog is up here) with
    /// <paramref name="host"/>, <paramref name="scan"/> and <see cref="RepoTabSession.TrustHostKeyAsync"/>; once the host
    /// is trusted and the dialog closed, <paramref name="retry"/> runs (once). The card is <paramref name="owner"/>'s and
    /// keyed by <paramref name="hostKey"/>: two tabs failing on one host get a card each, each with its own retry.
    /// <paramref name="askAI"/>: its Ask AI. UI thread.
    /// </summary>
    internal void ShowHostKeyToast(
        string title, string? detail, string? message, Func<CancellationToken, Task<HostKeyTrust.Host?>> host,
        Func<HostKeyTrust.Host, CancellationToken, Task<HostKeyTrust.Scan>> scan, Func<Task> retry, object owner,
        string hostKey, ToastAskAI? askAI = null) =>
        Toasts.Show(ToastKind.Failure, title, detail, message, new ToastAction("Trust Host…", () =>
        {
            if (Content?.XamlRoot is not { } root || DialogGate.IsShowing(root))
                return false;
            _ = TrustHostAsync(root, host, scan, retry);
            return true;
        }), owner, hostKey, askAI);

    /// <summary>The Trust Host dialog, then the retry when the host was trusted. Never throws (logged).</summary>
    private static async Task TrustHostAsync(
        XamlRoot root, Func<CancellationToken, Task<HostKeyTrust.Host?>> host,
        Func<HostKeyTrust.Host, CancellationToken, Task<HostKeyTrust.Scan>> scan, Func<Task> retry)
    {
        try
        {
            if (await TrustHostDialog.AskAsync(root, host, scan, RepoTabSession.TrustHostKeyAsync))
                await retry();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("MainWindow.TrustHost", error);
        }
    }

    /// <summary>Shows a success toast titled <paramref name="title"/> (<c>Undo Commit "Fix login"</c>), no detail.</summary>
    internal void ShowSuccess(string title) => Toasts.ShowSuccess(title);

    /// <summary>
    /// Shows the onboarding's card over the whole window while <see cref="Onboarding"/> is set, in this call (the
    /// click's frame), and removes it once cleared: the card spans RootGrid's three rows above the toasts and takes
    /// every click, and the title bar's tab strip and logo take none meanwhile (<see cref="Shell.TitleBar.BlocksInput"/>), so
    /// only the caption buttons stay live. The card takes the keyboard as it shows; <see cref="FocusShownTab"/> gives it
    /// back when the onboarding ends (<see cref="WindowManager.EndOnboarding"/>). While the tour's spotlight shows, the
    /// card stays down (<see cref="Spotlight"/>); an ended onboarding takes the spotlight down too. UI thread.
    /// </summary>
    private void ShowOnboardingCard()
    {
        RemoveOnboardingCard();
        // The tour's spotlight goes with its onboarding.
        if (Onboarding is null)
            _spotlight?.Hide();
        AppTitleBar.BlocksInput = Onboarding is not null || _spotlight?.IsShown == true;
        if (Onboarding is not { } onboarding || _spotlight?.IsShown == true)
            return;
        _onboardingCard = new OnboardingCard(this, onboarding);
        RootGrid.Children.Add(_onboardingCard);
    }

    private void RemoveOnboardingCard()
    {
        if (_onboardingCard is not { } shown)
            return;
        _onboardingCard = null;
        shown.Detach();
        RootGrid.Children.Remove(shown);
    }

    /// <summary>
    /// The tour's spotlight over this window (the Mac's SpotlightLayer), made on first use: its
    /// <see cref="SpotlightLayer.Show"/> puts it over the whole window in that call, above the toasts, and takes the
    /// onboarding's card down meanwhile (the Mac hides the card during the tour's stops; the card's focus guard would
    /// refuse the popover the keyboard); <see cref="SpotlightLayer.Hide"/> takes it out and brings the card back while
    /// the onboarding runs. The title bar takes no clicks but the caption buttons' while it shows. UI thread.
    /// </summary>
    internal SpotlightLayer Spotlight
    {
        get
        {
            if (_spotlight is null)
            {
                _spotlight = new SpotlightLayer(this);
                _spotlight.ShownChanged += OnSpotlightShownChanged;
            }

            return _spotlight;
        }
    }

    private void OnSpotlightShownChanged()
    {
        if (_closed || _spotlight is not { } layer)
            return;
        if (layer.IsShown)
        {
            // The card first: its focus guard must be gone before the popover takes the keyboard.
            RemoveOnboardingCard();
            if (!RootGrid.Children.Contains(layer))
                RootGrid.Children.Add(layer);
            AppTitleBar.BlocksInput = true;
            return;
        }

        RootGrid.Children.Remove(layer);
        AppTitleBar.BlocksInput = Onboarding is not null;
        if (Onboarding is { } onboarding && _onboardingCard is null)
        {
            _onboardingCard = new OnboardingCard(this, onboarding);
            RootGrid.Children.Add(_onboardingCard);
        }
    }

    /// <summary>
    /// Gives the keyboard back to the shown tab once the onboarding's card is gone (the Mac's focusShownTab): its graph
    /// when it shows one, else the first control of its content that takes the focus. On the next turn, once the card
    /// has left the tree. UI thread.
    /// </summary>
    internal void FocusShownTab() => DispatcherQueue.TryEnqueue(() =>
    {
        if (Onboarding is not null || ContentRoot() is null)
            return;
        UIElement? target = SelectedMenuHost is DependencyObject layout
            ? FirstVisible<Histq.App.Graph.GraphCanvas>(layout)
            : null;
        target ??= Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(ContentHost) as UIElement;
        target?.Focus(FocusState.Programmatic);
    });

    /// <summary>The first <typeparamref name="T"/> under <paramref name="root"/> (depth first) not inside a collapsed
    /// element; null when none.</summary>
    private static T? FirstVisible<T>(DependencyObject root)
        where T : UIElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is UIElement { Visibility: Visibility.Collapsed })
                continue;
            if (child is T found)
                return found;
            if (FirstVisible<T>(child) is { } deeper)
                return deeper;
        }

        return null;
    }

    // The keyboard focus across a minimize (the M11 follow-up: after a restore no element had the keys again).
    // fef04ea's terminal-only rule asked the terminal at the minimize seen through AppWindow.Changed, which worked for
    // Win+M but not for the caption Minimize button. Likely cause (read from the code, not traced): that path goes
    // through SC_MINIMIZE, which deactivates the window and takes the Win32 focus from the WebView2's child window
    // before the WM_SIZE that raises AppWindow.Changed, so the terminal no longer read as focused there, while Win+M
    // minimizes first. The window now remembers the focus itself, while it is active, and
    // gives it back after the restore: a terminal through WindowTerminals' focus request, anything else here.
    // The caption path then still failed in the VM (graph and terminal, Win+M fine). With these changes the VM run
    // showed the graph's and the terminal's focus back after a caption Minimize and a taskbar restore: the Deactivated
    // read only fills a gap in the trail, the minimize's popup test runs only while active, an element above RootGrid
    // is not a popup, and the Win32 focus is handed back to the window when empty before the element takes the focus.
    // The run was not traced, so which single change was decisive is not isolated.

    /// <summary>
    /// Follows the keyboard focus for <see cref="RestoreFocusAfterMinimize"/>: every focus change in the content while
    /// the window is active and not minimized, the focused element again as the window is minimized while still active
    /// (Win+M) or as it deactivates with nothing live remembered; the minimize and the restore (the presenter's state,
    /// compared on every AppWindow.Changed: the presenter itself does not change, so DidPresenterChange is not the
    /// signal) and the activations. In the constructor, so the drawers stop showing only after the focus is
    /// remembered.
    /// </summary>
    private void FollowFocus()
    {
        void OnGotFocus(object _, RoutedEventArgs args)
        {
            if (!_closed && _active && !_minimized)
                RememberFocus(args.OriginalSource as DependencyObject);
        }

        void OnChanged(AppWindow _, AppWindowChangedEventArgs __) => OnPresenterStateChanged();
        void OnActivated(object _, WindowActivatedEventArgs args) => OnFocusActivation(args.WindowActivationState);
        RootGrid.GotFocus += OnGotFocus;
        AppWindow.Changed += OnChanged;
        Activated += OnActivated;
        Closed += (_, _) =>
        {
            _closed = true;
            RootGrid.GotFocus -= OnGotFocus;
            AppWindow.Changed -= OnChanged;
            Activated -= OnActivated;
        };
    }

    /// <summary>The window was minimized or restored. Minimized: the focus is remembered (the terminal's case handed to
    /// <see cref="WindowTerminals.Minimized"/>, before its drawers stop showing) and waits for the restore. Restored:
    /// the drawers show again and the focus comes back once the window is also active.</summary>
    private void OnPresenterStateChanged()
    {
        if (_closed)
            return;
        bool minimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (minimized == _minimized)
            return;
        _minimized = minimized;
        if (minimized)
        {
            if (_active)
                RememberFocus(FocusedElement());
            _focusOnRestore = true;
            // Only a terminal that still shows: one of a tab switched away from (the switch's focus went to the title
            // bar, which is not remembered) never pulls the keys into the selected tab's terminal. Nor while the keys
            // are in a dialog or a popup (the palette, a flyout), whose focus is not remembered over the terminal's:
            // read live only while still active (Win+M); minimized after a deactivation (the caption Minimize button)
            // the live focus is the inactive window's, so the remembered element decides and the restore's
            // CanRestoreFocus guards the popup case.
            Terminals.Minimized(
                !(_active && IsFocusInPopup()) && LastFocus() is { } last && IsLive(last) && IsInTerminal(last));
            return;
        }

        Terminals.Restored();
        RestoreFocusAfterMinimize();
    }

    /// <summary>The window became active or inactive. Deactivated: the focused element is read only when nothing live is
    /// remembered yet (a focus given before the first activation); otherwise the trail taken while the window was the
    /// foreground one stays, as the caption Minimize button's path deactivates before the minimize shows and the focus
    /// read then is no longer the user's (an empty or unrelated one never replaces it). Restored without being
    /// activated (Win+Shift+M, Win+D twice while another app was in front), the focus waits for the window's next
    /// activation from the keyboard or the taskbar; a click into the window drops it (the user chose where the keys
    /// go).</summary>
    private void OnFocusActivation(WindowActivationState state)
    {
        if (_closed)
            return;
        _active = state != WindowActivationState.Deactivated;
        if (!_active)
        {
            if (!_minimized && (LastFocus() is not { } last || !IsLive(last)))
                RememberFocus(FocusedElement());
            return;
        }

        if (state == WindowActivationState.PointerActivated && !_minimized)
        {
            _focusOnRestore = false;
            Terminals.CancelFocusRestore();
        }

        RestoreFocusAfterMinimize();
    }

    /// <summary>
    /// Restored and active after a minimize: the remembered element gets the keyboard again, once. Under the onboarding
    /// the card's focus guard owns the keys, so it goes into the card (<see cref="FocusOnboardingCard"/>). A terminal
    /// asks through <see cref="WindowTerminals.RestoreFocus"/>, its only owner (the page's bounded attempt), on the next
    /// turn when no dialog is up and the focus is not in a popup meanwhile. Anything else (the graph, a list, a field)
    /// is focused here on the next turn under the same rule, when it is still in the live tree and shows. Whenever the
    /// terminal is not asked, its pending request is dropped (<see cref="WindowTerminals.CancelFocusRestore"/>).
    /// </summary>
    private void RestoreFocusAfterMinimize()
    {
        if (_closed || _minimized || !_active || !_focusOnRestore)
            return;
        _focusOnRestore = false;
        FrameworkElement? target = LastFocus();
        if (_spotlight is { IsShown: true } spotlight)
        {
            // The spotlight's focus guard owns the keys: its popover takes them.
            Terminals.CancelFocusRestore();
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed || !spotlight.IsShown || !CanRestoreFocus())
                    return;
                GiveWin32Focus();
                spotlight.TakeFocus();
            });
            return;
        }

        if (_onboardingCard is { } card)
        {
            Terminals.CancelFocusRestore();
            DispatcherQueue.TryEnqueue(() => FocusOnboardingCard(card, target));
            return;
        }

        if (IsInTerminal(target))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (CanRestoreFocus())
                    Terminals.RestoreFocus();
                else
                    Terminals.CancelFocusRestore();
            });
            return;
        }

        Terminals.CancelFocusRestore();
        if (target is null)
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!CanRestoreFocus() || !IsLive(target))
                return;
            GiveWin32Focus();
            target.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>After a restore the window's thread can be left without a Win32 focus (the caption Minimize button's
    /// path took it before the minimize), so the keys go nowhere even when XAML still holds the element: XAML's Focus
    /// on the element it already holds changes nothing. The window's own handle takes it then, which hands it to the
    /// content as an activation does; XAML's focused element gets the keys again.</summary>
    private void GiveWin32Focus()
    {
        if (GetFocus() == 0)
            SetFocus(Handle);
    }

    /// <summary>The onboarding's card takes the keyboard after a restore: the remembered element when it is the card's
    /// and still shows, else the card's first control. Nothing when the card is gone meanwhile.</summary>
    private void FocusOnboardingCard(OnboardingCard card, FrameworkElement? target)
    {
        if (_closed || !ReferenceEquals(_onboardingCard, card) || !CanRestoreFocus())
            return;
        GiveWin32Focus();
        if (target is not null && IsLive(target) && IsUnder(target, card) && target.Focus(FocusState.Programmatic))
            return;
        (Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(card) as Control)?.Focus(FocusState.Programmatic);
    }

    /// <summary>The window may move the focus: no dialog is up and the focus is not in a popup (a menu, a flyout).</summary>
    private bool CanRestoreFocus()
    {
        if (ContentRoot() is not { } root || DialogGate.IsShowing(root))
            return false;
        return !IsFocusInPopup();
    }

    /// <summary>The keyboard focus is now outside the window's content: in a popup (a menu, a flyout, the palette) or a
    /// dialog. An element above the content (the window's root, which can hold the focus after a deactivation) is not
    /// a popup.</summary>
    private bool IsFocusInPopup() =>
        FocusedElement() is { } focused && !IsUnder(focused, RootGrid) && !IsUnder(RootGrid, focused);

    /// <summary>Remembers <paramref name="focused"/> when it is a control of the window's content that shows
    /// (<see cref="IsInContent"/>); else keeps the last one.</summary>
    private void RememberFocus(DependencyObject? focused)
    {
        if (focused is FrameworkElement element && IsInContent(element))
            _lastFocus = new WeakReference<FrameworkElement>(element);
    }

    private FrameworkElement? LastFocus() =>
        _lastFocus is not null && _lastFocus.TryGetTarget(out FrameworkElement? element) ? element : null;

    /// <summary>The content's XamlRoot; null once the window closed, when reading Content throws (0x800710DD), also
    /// in an event WinUI raises during the close before Closed ran.</summary>
    private XamlRoot? ContentRoot()
    {
        if (_closed)
            return null;
        try
        {
            return Content?.XamlRoot;
        }
        catch (COMException error) when ((uint)error.HResult == 0x800710DD)
        {
            return null;
        }
    }

    private DependencyObject? FocusedElement() =>
        ContentRoot() is { } root
            ? Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) as DependencyObject
            : null;

    /// <summary><paramref name="element"/> is loaded in this window's tree, under its content and shows.</summary>
    private bool IsLive(FrameworkElement element) =>
        element.IsLoaded && ContentRoot() is { } root && ReferenceEquals(element.XamlRoot, root)
        && IsInContent(element);

    /// <summary><paramref name="element"/> is under the window's content (not in a popup), not in the title bar, and no
    /// element on its path is collapsed (a hidden tab's layout).</summary>
    private bool IsInContent(DependencyObject element)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, AppTitleBar) || node is UIElement { Visibility: Visibility.Collapsed })
                return false;
            if (ReferenceEquals(node, RootGrid))
                return true;
        }

        return false;
    }

    private static bool IsUnder(DependencyObject element, DependencyObject ancestor)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, ancestor))
                return true;
        }

        return false;
    }

    /// <summary><paramref name="element"/> is a terminal's page (<see cref="TerminalWebView.HasFocus"/>'s test).</summary>
    private static bool IsInTerminal(DependencyObject? element)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is TerminalWebView)
                return true;
        }

        return false;
    }

    /// <summary>The recent repos changed (saved after an open): its Welcome page lists them again.</summary>
    internal void ShowRecentRepos() => ContentHost.ShowRecentRepos();

    // Welcome tabs' state (the Mac's WindowModel.welcomes, WindowModel.swift 155-161, 472-502, 1259, 2235-2251 at
    // dc864cb).

    /// <summary>The Welcome tabs' state by tab id: made on first use (<see cref="WelcomeFor"/>), it outlives the page
    /// across tab switches, and stops (its clone with it) once its tab closes, takes a repo or leaves the window, and
    /// when the window closes.</summary>
    private readonly Dictionary<Guid, WelcomeState> _welcomes = [];

    /// <summary>The state of Welcome tab <paramref name="tabId"/>, made on first use: what its page shows, and the clone
    /// that runs there while another tab shows. UI thread.</summary>
    internal WelcomeState WelcomeFor(Guid tabId)
    {
        if (!_welcomes.TryGetValue(tabId, out WelcomeState? state))
        {
            state = new WelcomeState(this, tabId);
            _welcomes[tabId] = state;
        }

        return state;
    }

    /// <summary>
    /// Takes in a running clone's form (the onboarding's Clone step ended while it ran; the Mac's adoptWelcome): the
    /// selected Welcome tab gets it, else another Welcome tab, else a new one (never one whose own clone runs, nor the
    /// demo tab), and is selected. That tab's own state stops; the clone's progress shows there and the repo opens in
    /// that tab when it ends (toasts and recents as any Welcome clone); closing the tab or the window stops it. The
    /// caller took <paramref name="form"/>'s root out of its own tree and dropped its own Finished handlers first.
    /// Returns the tab's id. UI thread.
    /// </summary>
    internal Guid AdoptWelcomeClone(CloneFormView form)
    {
        bool Takes(WindowTabs.Tab tab) => tab.Path is null && !tab.IsDemo && !tab.Archived
            && !(_welcomes.TryGetValue(tab.Id, out WelcomeState? state) && state.IsCloning);

        Guid id;
        if (Tabs.SelectedTabId is { } selected && Tabs.Tabs.FirstOrDefault(tab => tab.Id == selected) is { } shown
            && Takes(shown))
        {
            id = selected;
        }
        else if (Tabs.Tabs.FirstOrDefault(Takes) is { } other)
        {
            id = other.Id;
        }
        else
        {
            Apply(model => model.OpenTab(null));
            id = Tabs.SelectedTabId!.Value;
        }

        StopWelcomes([id]);
        _welcomes[id] = new WelcomeState(this, id, form);
        // A page showing the state just stopped is made again on the adopted one.
        ContentHost.UnmountWelcome(id);
        Apply(model => model.SelectTab(id));
        return id;
    }

    /// <summary>Stops the state of every Welcome tab that is gone or has a repo now.</summary>
    private void PruneWelcomes()
    {
        if (_welcomes.Count == 0)
            return;
        var welcomeTabs = new HashSet<Guid>(Tabs.Tabs.Where(tab => tab.Path is null).Select(tab => tab.Id));
        StopWelcomes([.. _welcomes.Keys.Where(id => !welcomeTabs.Contains(id))]);
    }

    private void StopWelcomes(IReadOnlyList<Guid> ids)
    {
        foreach (Guid id in ids)
        {
            if (_welcomes.Remove(id, out WelcomeState? state))
                state.Stop();
        }
    }

    /// <summary>The selected tab's mounted repo session (<see cref="TabContentHost.SelectedSession"/>); null for a
    /// tab without one. UI thread.</summary>
    internal RepoTabSession? SelectedSession => ContentHost.SelectedSession;

    /// <summary>Tab <paramref name="id"/>'s mounted repo session (<see cref="TabContentHost.SessionOf"/>). UI
    /// thread.</summary>
    internal RepoTabSession? SessionOf(Guid id) => ContentHost.SessionOf(id);

    /// <summary>The selected tab's mounted repo layout as its menus' host (<see cref="TabContentHost.MenuHostOf"/>); null
    /// for a tab without one. UI thread.</summary>
    internal Sidebar.IRepoMenuHost? SelectedMenuHost =>
        Tabs.SelectedTabId is { } id ? ContentHost.MenuHostOf(id) : null;

    /// <summary><see cref="SelectedSession"/> changed (<see cref="TabContentHost.SelectedSessionChanged"/>). UI
    /// thread.</summary>
    internal event Action<RepoTabSession?>? SelectedSessionChanged
    {
        add => ContentHost.SelectedSessionChanged += value;
        remove => ContentHost.SelectedSessionChanged -= value;
    }

    /// <summary>
    /// The window as the session saves it: its own native "group" <paramref name="order"/> (front first; Windows has no
    /// native window tabs, so each window is alone in its group), its normal frame in physical screen pixels, its tabs.
    /// </summary>
    internal SavedWindow Saved(int order) =>
        new(_frame.X, _frame.Y, _frame.Width, _frame.Height, Group: order, TabIndex: 0, IsSelectedInGroup: true,
            Tabs.SavedTabs, Tabs.SavedSelectedIndex, Tabs.SavedTabGroups, Tabs.SavedClosedGroups);

    /// <summary>The window as <c>session.json</c> keeps a workspace window (<see cref="WorkspaceLayout"/>): as
    /// <see cref="Saved"/>, with its selected tab's path and its collapsed groups instead of its tabs (those are in
    /// the workspace file).</summary>
    internal WorkspaceLayout.Window LayoutWindow(int order) =>
        Tabs.LayoutWindow(WindowId, _frame.X, _frame.Y, _frame.Width, _frame.Height, order);

    /// <summary>The workspace label in the command bar from <see cref="Workspace"/> as it is now (name, read-only, last
    /// write's error).</summary>
    internal void ShowWorkspace() => AppCommandBar.ShowWorkspace(_workspace);

    /// <summary>
    /// Takes the saved frame (physical screen pixels, as <see cref="Saved"/> writes it) when it is big enough and its
    /// top edge lies on a display's work area, so the title bar can always be reached; else the system places the window.
    /// A frame wider or taller than that work area (a corrupt or hand-edited session) is cut to it, moved to its edge
    /// on that axis.
    /// </summary>
    private void RestoreFrame(SavedWindow saved)
    {
        if (!double.IsFinite(saved.X) || !double.IsFinite(saved.Y) || !double.IsFinite(saved.Width)
            || !double.IsFinite(saved.Height) || saved.Width < MinRestoredWidth || saved.Height < MinRestoredHeight
            || Math.Abs(saved.X) > int.MaxValue / 2 || Math.Abs(saved.Y) > int.MaxValue / 2
            || saved.Width > int.MaxValue / 2 || saved.Height > int.MaxValue / 2)
            return;

        var frame = new RectInt32((int)saved.X, (int)saved.Y, (int)saved.Width, (int)saved.Height);
        if (DisplayArea.GetFromRect(frame, DisplayAreaFallback.None) is not { } display)
            return;
        RectInt32 work = display.WorkArea;
        if (frame.Width > work.Width)
            frame = new RectInt32(work.X, frame.Y, work.Width, frame.Height);
        if (frame.Height > work.Height)
            frame = new RectInt32(frame.X, work.Y, frame.Width, work.Height);
        bool topOnScreen = frame.Y >= work.Y && frame.Y < work.Y + work.Height
            && frame.X < work.X + work.Width && frame.X + frame.Width > work.X;
        if (topOnScreen)
            AppWindow.MoveAndResize(frame);
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidPositionChange && !args.DidSizeChange)
            return;
        if (sender.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored })
            return;
        _frame = new RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The footer's running status (RunningStatus, RepoActionBar.swift 249-300 at 888c259): the ring and the title in
    /// <see cref="PaletteResources.RunningStatusText"/>, the ring fading in (MotionStandardDuration) once SpinnerDelay
    /// passed, the title pulsing (SkeletonPulse, Loadable.swift at 888c259: opacity 1 to 0.45 over 0.9 s and back, none
    /// while Windows' animations are off); it follows the selected tab's session from now on, and lets it go when the
    /// window closes.
    /// </summary>
    private void AttachRunningStatus()
    {
        Brush brush = PaletteResources.RunningStatusText;
        RunningStatusText.Foreground = brush;
        RunningSpinner.Foreground = brush;
        RunningSpinner.OpacityTransition = new ScalarTransition
        {
            Duration = PaletteResources.TimeSpan("MotionStandardDuration"),
        };
        _runningSpinnerTimer = DispatcherQueue.CreateTimer();
        _runningSpinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _runningSpinnerTimer.IsRepeating = false;
        _runningSpinnerTimer.Tick += (_, _) =>
        {
            if (RunningStatus.Visibility != Visibility.Visible)
                return;
            RunningSpinner.IsActive = true;
            RunningSpinner.Opacity = 1;
        };

        var pulse = new DoubleAnimation
        {
            From = 1,
            To = 0.45,
            Duration = new Duration(TimeSpan.FromSeconds(0.9)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(pulse, RunningStatusText);
        Storyboard.SetTargetProperty(pulse, "Opacity");
        _runningPulse = new Storyboard();
        _runningPulse.Children.Add(pulse);

        ContentHost.SelectedSessionChanged += FollowRunning;
        Closed += (_, _) =>
        {
            ContentHost.SelectedSessionChanged -= FollowRunning;
            FollowRunning(null);
        };
        FollowRunning(ContentHost.SelectedSession);
    }

    /// <summary>The footer's Activity log button (MainView.swift 276-289 at d4011a0): on while a repo tab is selected; a
    /// click opens that tab's log (<see cref="OpenActivityLog"/>).</summary>
    private void AttachActivityLog()
    {
        void Follow(RepoTabSession? session) => ActivityLogButton.IsEnabled = session is not null;
        ActivityLogButton.Click += (_, _) => OpenActivityLog();
        ContentHost.SelectedSessionChanged += Follow;
        Closed += (_, _) => ContentHost.SelectedSessionChanged -= Follow;
        Follow(ContentHost.SelectedSession);
    }

    /// <summary>Opens the selected repo tab's Activity log (<see cref="ActivityLogDialog"/>), its times in the dateFormat
    /// preference; nothing without a repo tab selected or while another dialog is up. UI thread.</summary>
    internal void OpenActivityLog()
    {
        if (ContentHost.SelectedSession is { } session)
            _ = ActivityLogDialog.OpenAsync(Content?.XamlRoot, session, Manager.GraphLook.DateFormat);
    }

    /// <summary>The footer's running status follows <paramref name="session"/> (the selected tab's; null: none). Another
    /// tab's operation shows at once, its ring after the delay again. UI thread.</summary>
    private void FollowRunning(RepoTabSession? session)
    {
        if (ReferenceEquals(session, _runningSession))
            return;
        if (_runningSession is { } old)
            old.RunningChanged -= UpdateRunningStatus;
        _runningSession = session;
        if (session is not null)
            session.RunningChanged += UpdateRunningStatus;
        HideRunningStatus();
        UpdateRunningStatus();
    }

    /// <summary>
    /// Shows the followed session's newest running operation (<see cref="RepoTabSession.RunningTitle"/>, sanitized,
    /// with "…"), in the frame it started (the session adds it before its first await, then raises
    /// <see cref="RepoTabSession.RunningChanged"/>): the title at once, the ring after SpinnerDelay, the pulse from the
    /// start. A newer operation while one runs only swaps the title. Hidden when nothing runs. UI thread.
    /// </summary>
    private void UpdateRunningStatus()
    {
        if (_runningSession?.RunningTitle is not { } title)
        {
            HideRunningStatus();
            return;
        }

        RunningStatusText.Text = DisplayText.Sanitize(title) + "\u2026";
        if (RunningStatus.Visibility == Visibility.Visible)
            return;
        RunningStatus.Visibility = Visibility.Visible;
        _runningSpinnerTimer?.Start();
        if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
            _runningPulse?.Begin();
    }

    /// <summary>Nothing runs (or another tab was selected): the status collapses, its ring stops and goes back to
    /// transparent, the pulse stops. UI thread.</summary>
    private void HideRunningStatus()
    {
        _runningSpinnerTimer?.Stop();
        _runningPulse?.Stop();
        RunningSpinner.IsActive = false;
        RunningSpinner.Opacity = 0;
        RunningStatusText.Text = string.Empty;
        RunningStatus.Visibility = Visibility.Collapsed;
    }

#if HISTQ_QA
    /// <summary>The footer's running status as shown now: its title (null while collapsed) and whether its ring is
    /// shown (the SpinnerDelay passed). For the QA probes.</summary>
    internal (string? Title, bool SpinnerShown) QaRunningStatus =>
        (RunningStatus.Visibility == Visibility.Visible ? RunningStatusText.Text : null,
            RunningStatus.Visibility == Visibility.Visible && RunningSpinner.IsActive);
#endif

    /// <summary>The footer's path: the selected tab's folder, sanitized (none for a Welcome tab), its tooltip the same.</summary>
    private void UpdateFooter()
    {
        string path = DisplayText.Sanitize(Tabs.SelectedIndex is { } index ? Tabs.Tabs[index].Path : null);
        if (string.Equals(PathText.Text, path, StringComparison.Ordinal))
            return;
        PathText.Text = path;
        ToolTipService.SetToolTip(PathText, path.Length == 0 ? null : path);
    }

#if HISTQ_QA
    private static GraphCanvas NewQaGraph()
    {
        var graph = new GraphCanvas();
        AutomationProperties.SetName(graph, "Commit graph");
        return graph;
    }
#endif

    /// <summary>
    /// Rebuilds the joined sheet: inset 8 epx from the window's left and right edges (from the vertical tabs' trailing
    /// edge with the tabs on the left), from the title bar's bottom edge down to the footer's top, with the selected tab
    /// joined to it (its selected row, on the left).
    /// </summary>
    private void UpdateSheet()
    {
        bool left = _tabPosition == TabPosition.Left;
        double inset = SheetTabShape.SheetInset;
        double leading = left ? inset + VerticalTabs.Width : inset;
        double top = AppTitleBar.ActualHeight;
        var sheet = new Rect(
            leading,
            top,
            Math.Max(0, RootGrid.ActualWidth - leading - inset),
            Math.Max(0, RootGrid.ActualHeight - top - Footer.ActualHeight));
        Rect? tab = left ? SelectedRowBounds() : SelectedTabBounds();
        if (_sheetBuilt && sheet == _sheetRect && tab == _sheetTab)
            return;
        // A new Data lays the window out again (RootGrid.LayoutUpdated calls back here): counted by the strip's
        // layout-loop tripwire, which holds the sheet as it is for the rest of a turn that loops.
        if (!AppTitleBar.TabStrip.CountPass("MainWindow.UpdateSheet"))
            return;

#if HISTQ_QA
        QaSheetUpdateCount++;
#endif
        _sheetBuilt = true;
        _sheetRect = sheet;
        _sheetTab = tab;
        SheetPath.Data = SheetTabShape.Create(sheet, tab, joinedLeft: left);
        // Only on top: the Mac's vertical tabs have none.
        UpdateTabShadow(left ? null : SheetTabShape.JoinedTab(sheet, tab));
    }

    /// <summary>
    /// The selected tab's soft shadow (SelectedTabShadow in App/Window/TabStrip.swift at d4ecc67, 697ef67): behind the
    /// sheet, around the tab joined to it (<paramref name="tab"/>, its bottom on the sheet's top edge; null hides it),
    /// drawn outside the tab's shape only, so no edge and no darker core shows under the translucent sheet, fading in
    /// from the tab's top and stopping at its bottom, so it never darkens the sheet's content. It moves with the tab by
    /// a render transform (no layout pass) and is drawn again only for another tab size. UI thread.
    /// </summary>
    private void UpdateTabShadow(Rect? tab)
    {
        if (tab is not { Width: > 0, Height: > 0 } t)
        {
            _tabShadowSize = null;
            if (_tabShadow is { Visibility: Visibility.Visible } hidden)
                hidden.Visibility = Visibility.Collapsed;
            return;
        }

        CanvasControl shadow = _tabShadow ??= NewTabShadow();
        double flare = SheetTabShape.Flare;
        var size = new Size(t.Width, t.Height);
        if (_tabShadowSize != size)
        {
            _tabShadowSize = size;
            shadow.Width = t.Width + (2 * (flare + TabShadowReach));
            shadow.Height = t.Height + TabShadowReach;
            shadow.Invalidate();
        }

        _tabShadowPlace.X = t.X - flare - TabShadowReach;
        _tabShadowPlace.Y = t.Y - TabShadowReach;
        if (shadow.Visibility != Visibility.Visible)
            shadow.Visibility = Visibility.Visible;
    }

    /// <summary>The shadow's canvas: RootGrid's first child (behind the sheet and everything else), over the title bar
    /// and sheet rows, sized and placed by <see cref="UpdateTabShadow"/>; it takes no input and is not read by UI
    /// Automation.</summary>
    private CanvasControl NewTabShadow()
    {
        var shadow = new CanvasControl
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            RenderTransform = _tabShadowPlace,
        };
        Grid.SetRowSpan(shadow, 2);
        AutomationProperties.SetAccessibilityView(shadow, AccessibilityView.Raw);
        shadow.Draw += DrawTabShadow;
        RootGrid.Children.Insert(0, shadow);
        Closed += (_, _) => shadow.RemoveFromVisualTree();
        return shadow;
    }

    /// <summary>The shadow of the tab shape (flares included) at the canvas's reach, black blurred by
    /// <see cref="TabShadowRadius"/> in <see cref="TabShadowColor"/>, clipped to outside the shape and faded by a
    /// gradient: clear at the tab's top, full from half its height down (SelectedTabShadow's mask).</summary>
    private void DrawTabShadow(CanvasControl sender, CanvasDrawEventArgs args)
    {
        try
        {
            if (_tabShadowSize is not { } size)
                return;
            float flare = (float)SheetTabShape.Flare;
            float width = (float)(size.Width + (2 * (flare + TabShadowReach)));
            float height = (float)(size.Height + TabShadowReach);
            using CanvasGeometry shape = SheetTabShape.TabShape(
                sender, new Rect(flare + TabShadowReach, TabShadowReach, size.Width, size.Height));
            using CanvasGeometry bounds = CanvasGeometry.CreateRectangle(sender, 0, 0, width, height);
            using CanvasGeometry outside = bounds.CombineWith(shape, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
            using var source = new CanvasCommandList(sender);
            using (CanvasDrawingSession list = source.CreateDrawingSession())
                list.FillGeometry(shape, Colors.Black);
            using var blurred = new ShadowEffect
            {
                Source = source,
                BlurAmount = TabShadowRadius,
                ShadowColor = TabShadowColor,
            };
            using var fade = new CanvasLinearGradientBrush(sender, Colors.Transparent, Colors.Black)
            {
                StartPoint = new Vector2(0, TabShadowReach),
                EndPoint = new Vector2(0, TabShadowReach + (0.5f * (height - TabShadowReach))),
            };
            using (args.DrawingSession.CreateLayer(fade, outside))
                args.DrawingSession.DrawImage(blurred);
        }
        catch (Exception error)
        {
            // A draw that throws would end the app: the tab goes without its shadow.
            CrashLog.Recovered("MainWindow tab shadow (not drawn)", error);
        }
    }

    /// <summary>
    /// The window's icon on AppWindow (title bar, taskbar, Alt+Tab; the M0–M2 carry-over): the exe's own icon, which
    /// the build embeds from Assets\Histq.ico (ApplicationIcon), read once. A failure is logged and the window keeps
    /// the system's icon.
    /// </summary>
    private void SetWindowIcon()
    {
        try
        {
            if (!s_iconRead)
            {
                s_iconRead = true;
                if (Environment.ProcessPath is { } exe && ExtractIconEx(exe, 0, out nint large, out nint small, 1) > 0)
                {
                    if (small != 0)
                        DestroyIcon(small);
                    // Kept for the process's life: every window shows it.
                    if (large != 0)
                        s_icon = Win32Interop.GetIconIdFromIcon(large);
                }
            }

            if (s_icon is { } icon)
                AppWindow.SetIcon(icon);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("MainWindow icon (system icon kept)", error);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(
        string file, int index, out nint large, out nint small, uint count);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("user32.dll")]
    private static extern nint GetFocus();

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint window);

    /// <summary>
    /// The selected tab's bounds in RootGrid (and so SheetPath) coordinates as the strip shows it (mid-slide included),
    /// or null before layout, or while the tab is hidden or cut by the track's edge or a narrow window.
    /// </summary>
    private Rect? SelectedTabBounds()
    {
        TabStrip strip = AppTitleBar.TabStrip;
        if (strip.XamlRoot is null || strip.SelectedTabRect() is not { } tab)
            return null;
#if HISTQ_QA
        QaTransformToVisualCount++;
#endif
        return strip.TransformToVisual(RootGrid).TransformBounds(tab);
    }

    /// <summary>The vertical tabs' selected row in RootGrid (and so SheetPath) coordinates, or null before layout,
    /// for a pinned cell, or while the row is cut by the list's scrolled edge.</summary>
    private Rect? SelectedRowBounds()
    {
        if (VerticalTabs.XamlRoot is null || VerticalTabs.SelectedRowRect() is not { } row)
            return null;
#if HISTQ_QA
        QaTransformToVisualCount++;
#endif
        return VerticalTabs.TransformToVisual(RootGrid).TransformBounds(row);
    }

    /// <summary>
    /// Caption buttons (design §1): transparent backgrounds, hover fill white at 0.10, pressed 0.20; Close hover stays
    /// the system red. The system ignores alpha on foreground colors, so white at 0.85 (active) and 0.45 (inactive) are
    /// pre-blended over the window base (CaptionForegroundColor, CaptionInactiveForegroundColor).
    /// </summary>
    private static void StyleCaptionButtons(AppWindowTitleBar bar)
    {
        var foreground = PaletteResources.Color("CaptionForegroundColor");
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonHoverBackgroundColor = PaletteResources.Color("HoverFillColor");
        bar.ButtonPressedBackgroundColor = PaletteResources.Color("PressedFillColor");
        bar.ButtonForegroundColor = foreground;
        bar.ButtonHoverForegroundColor = foreground;
        bar.ButtonPressedForegroundColor = foreground;
        bar.ButtonInactiveForegroundColor = PaletteResources.Color("CaptionInactiveForegroundColor");
    }
}
