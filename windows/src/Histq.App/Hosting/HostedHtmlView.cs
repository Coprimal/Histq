// Ported from GitHubHTMLView.swift at 76522de (HostedHTMLView 17, GitHubHTMLPage 104-170, the navigation policy
// 310-325, GitHubLinks 406). A host's HTML (GitHub's sanitized body_html and the markup Histq builds around it) in a
// WebView2 locked down like a read-only page: InPrivate, its own user data folder, no page script, no web messages,
// host objects, dev tools, status bar, autofill, context menus, zoom, pinch zoom, swipe navigation, browser keys or
// reputation checks, and a Content-Security-Policy that allows no load at all (an image shows as its alt text).
//
// Windows differences: the Mac loads the page as about:blank through loadHTMLString; WebView2's NavigateToString stops
// at 2 MB, so the page is served from a fixed origin (PageUrl, under the reserved .invalid name: a request that ever
// got past the handler fails DNS instead of reaching a server) by a WebResourceRequested handler that sees every
// request (filter "*", every context and source) and answers only the page document, once per load of the host's own;
// everything else gets an empty 403. The CSP goes in that answer's header and in the document's head. The Mac counts
// its expected loads the same way (a superseded load still asks first). Measuring runs through ExecuteScriptAsync,
// which WebView2 runs even with page script off, as the Mac's callAsyncJavaScript in the app's content world does; the
// patch goes in as a JSON literal written by Utf8JsonWriter (never text spliced into the script). Wheel input comes to
// XAML first (the control is composition-hosted), so a vertical wheel over the page scrolls the outer ScrollViewer.
// WebView2 paints a view only up to about 16,384 physical px of its own height (measured in the VM: a 192,890 DIP view
// at 200 % painted nothing below 16,738 px; a short view below a 190,000 DIP spacer painted), so the control stays as
// tall as the page while its WebView2 is at most MaxViewPx tall, placed at AnchorTop in it with the document shifted by
// the same amount (window.scrollTo, else a translateY on the body), and moved near the visible band as the outer
// ScrollViewer scrolls (re-anchoring).
// No WebView2 Runtime (or one that does not start): IsRuntimeMissing and the RuntimeMissing event, for the caller's
// "Open on <host>" card. Nothing here logs the page, its requests or its URLs: the counters are counts, and only a
// link the user clicked reaches BrowserLaunch. UI thread.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Windows.System;

namespace Histq.App.Hosting;

/// <summary>
/// What the app changed on a loaded page without loading it again (HostedHTMLPatch, GitHubHTMLView.swift at
/// 76522de): a slot's height in DIPs (a reply field grown to more lines), whether a <c>thread-&lt;n&gt;</c> or
/// <c>gthread-&lt;n&gt;</c> element has the <c>collapsed</c> class, the editor slots shown open (<c>cedit-…</c>) and the
/// Show toggle slots shown open (<c>cshow-…</c>). Applied before every measurement. Ids are the page's own
/// (<see cref="HostedHtmlView"/>'s slot formats); nothing inside a host's <c>.body</c> changes.
/// </summary>
internal sealed record HostedHtmlPatch
{
    public IReadOnlyDictionary<string, double> SlotHeights { get; init; } = new Dictionary<string, double>();

    public IReadOnlyDictionary<string, bool> Collapsed { get; init; } = new Dictionary<string, bool>();

    public IReadOnlyCollection<string> Editing { get; init; } = [];

    public IReadOnlyCollection<string> Shown { get; init; } = [];
}

/// <summary>What a <see cref="HostedHtmlView"/> saw and did, for the probes: counts only.</summary>
internal readonly record struct HostedHtmlCounters(
    int RequestsSeen,
    int DocumentsServed,
    int RequestsDenied,
    int NavigationsStarted,
    int NavigationsCancelled,
    int FrameNavigationsCancelled,
    int NewWindowsCancelled,
    int LinksHandedOff,
    int WheelForwarded);

/// <summary>
/// A page of a host's HTML for a scroll view (HostedHTMLView, GitHubHTMLView.swift at 76522de): one instance is one
/// page (<see cref="LoadAsync"/>). Its height is always the content's (<see cref="ContentHeight"/>), the page never
/// scrolls itself for the user (the stylesheet's <c>html, body { overflow: hidden }</c>), and its vertical wheel input
/// scrolls the enclosing ScrollViewer (<see cref="OuterScrollViewer"/>, else the nearest ancestor). A page taller than
/// <see cref="MaxViewDip"/> shows through a WebView2 of that height at <see cref="AnchorTop"/>, the document shifted to
/// match, re-anchored around the ScrollViewer's visible band while <see cref="FollowsScroll"/>. Every measurement (after
/// the load, a width change and <see cref="Patch"/>) updates <see cref="SlotRects"/> and raises <see cref="Measured"/>.
/// Hidden until its first measurement (no white frame before the stylesheet applies). UI thread.
/// </summary>
internal sealed partial class HostedHtmlView : UserControl
{
    /// <summary>The page's fixed origin and only document. <c>.invalid</c> is reserved (RFC 6761): never resolved.</summary>
    public const string PageUrl = "https://page.histq.invalid/";

    /// <summary>The policy, in the document's answer header and its head's first element. <c>form-action</c> and
    /// <c>base-uri</c> do not fall back to <c>default-src</c>: without the latter a page's <c>&lt;base href&gt;</c>
    /// would retarget its relative and fragment links to another host, handed to the browser. <c>script-src</c>,
    /// <c>object-src</c> and <c>img-src</c> fall back to <c>default-src 'none'</c>; they are spelled out so a later
    /// change to <c>default-src</c> cannot open them (the measuring script runs through ExecuteScriptAsync, which the
    /// page's policy does not govern).</summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'none'; object-src 'none'; img-src 'none'; style-src 'unsafe-inline'; "
        + "form-action 'none'; base-uri 'none'";

    private const string PageHost = "page.histq.invalid";

    private const string DocumentHeaders =
        "Content-Type: text/html; charset=utf-8\nContent-Security-Policy: " + ContentSecurityPolicy;

    /// <summary>The WebView2's greatest height, physical px: under the ~16,384 px WebView2 paints of a view.</summary>
    public const double MaxViewPx = 16000;

    /// <summary>The frame before the first measurement.</summary>
    private const double MinimumHeight = 40;

    /// <summary>How far short of the measured height (DIPs) a scroll may stop at the page's end and still count as
    /// taken: the document's own end (its rounded scrollHeight, trailing margins) can stop before the body's ceiled
    /// height; a scroll stopped further short is refused, and the shift goes by translateY.</summary>
    private const double EndSlack = 100;

    /// <summary>DIPs per wheel notch, as the vertical tabs panel scrolls.</summary>
    private const double WheelStep = 48;

    /// <summary>Measurements in a row that found the page's viewport not at the view's width yet, before the last one
    /// is taken as it is.</summary>
    private const int WidthRetries = 20;

    /// <summary>HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND): what WebView2 reports when no runtime is installed.</summary>
    private const int RuntimeNotFound = unchecked((int)0x80070002);

    /// <summary>
    /// The measuring script (GitHubHTMLPage.measureScript at 76522de) after <c>const {heights, collapsed, editing,
    /// shown} = &lt;patch&gt;;</c>: first the patch, then the body's border box (not
    /// <c>documentElement.scrollHeight</c>, which is never less than the view's own height and so would never let it
    /// shrink), and every <c>data-slot</c> element's frame in the page. A slot inside a host's HTML (<c>.body</c>) is
    /// skipped: only Histq's own markup places native views; so is a hidden one (a collapsed thread, a closed editor),
    /// which has no box. Only the timeline's own id formats count (<c>avatar-d</c>, <c>avatar-c|i|r&lt;n&gt;</c>,
    /// <c>chevron-&lt;n&gt;</c>, <c>reply-&lt;n&gt;</c> and their general-thread <c>g</c> forms, a comment's
    /// <c>cmenu|cedit|creact|cadd|cpen|cshow|csugg-&lt;g|r&gt;&lt;n&gt;</c>, the description's
    /// <c>creact|cmenu|cpen|cedit-d</c>), and only <c>g?thread-&lt;n&gt;</c> for <c>collapsed</c>. Returns the height,
    /// the page's width (0 while its viewport is not sized), <c>devicePixelRatio</c>, the document's shift (its scroll
    /// plus a translateY on the body, <see cref="AnchorTop"/>'s counterpart), the document's scrollHeight (where a
    /// scroll stops: scrollHeight minus the view's height) and the slots in CSS px, in the document's
    /// own coordinates (the shift added back; the body's height is a layout size, which neither shift changes).
    /// </summary>
    private const string MeasureBody = """
        const own = /^(avatar-d|avatar-[cir][0-9]+|g?chevron-[0-9]+|g?reply-[0-9]+|c(menu|edit|react|add|pen|show|sugg)-[gr][0-9]+|c(react|menu|pen|edit)-d)$/;
        for (const slot of document.querySelectorAll('[data-slot]')) {
          if (slot.closest('.body') || !own.test(slot.dataset.slot)) continue;
          const id = slot.dataset.slot;
          const height = heights[id];
          if (height !== undefined) slot.style.height = height + 'px';
          if (id.startsWith('cedit-')) slot.classList.toggle('open', editing.includes(id));
          if (id.startsWith('cshow-')) slot.classList.toggle('open', shown.includes(id));
        }
        for (const [id, on] of Object.entries(collapsed)) {
          if (!/^g?thread-[0-9]+$/.test(id)) continue;
          const element = document.getElementById(id);
          if (element && !element.closest('.body')) element.classList.toggle('collapsed', on);
        }
        const transform = getComputedStyle(document.body).transform;
        const lift = transform && transform !== 'none' ? -new DOMMatrixReadOnly(transform).m42 : 0;
        const slots = [];
        for (const slot of document.querySelectorAll('[data-slot]')) {
          if (slot.closest('.body') || !own.test(slot.dataset.slot) || !slot.getClientRects().length) continue;
          const r = slot.getBoundingClientRect();
          slots.push({id: slot.dataset.slot, x: r.left + scrollX, y: r.top + scrollY + lift, w: r.width, h: r.height});
        }
        return {height: Math.ceil(document.body.getBoundingClientRect().height), width: innerWidth,
          dpr: devicePixelRatio, shift: scrollY + lift, scrollHeight: document.scrollingElement.scrollHeight, slots};
        """;

    /// <summary>One environment for every page (one browser process group and user data folder); recreated after a
    /// failed start.</summary>
    private static Task<CoreWebView2Environment>? s_environment;

    /// <summary>The Chromium switches of <see cref="AdditionalBrowserArguments"/> by default: every http(s) connection
    /// goes to a proxy that refuses it (loopback included: <c>&lt;-loopback&gt;</c> drops Chromium's implicit bypass), so
    /// the hosted pages never reach the network. Cancelling a navigation is not enough: the VM's <c>diag.leak</c> rows saw
    /// an iframe and a meta refresh each open a socket to their host before <c>FrameNavigationStarting</c> /
    /// <c>NavigationStarting</c> cancelled them. Pages come only from <c>WebResourceRequested</c>, which runs before any
    /// proxy. Both switches are in Microsoft's list of WebView2 browser flags.</summary>
    public const string DefaultBrowserArguments =
        "--proxy-server=http://127.0.0.1:1 --proxy-bypass-list=<-loopback>";

    /// <summary>The switches the shared environment starts with (<see cref="CoreWebView2EnvironmentOptions"/>'s
    /// AdditionalBrowserArguments; empty: none). Process-wide: read once, when the first page creates the environment,
    /// so a change must come before that (the probe's flag is read at launch).</summary>
    internal static string AdditionalBrowserArguments { get; set; } = DefaultBrowserArguments;

    private readonly WebView2 _web;
    private readonly Stopwatch _loadClock = new();
    private readonly Stopwatch _anchorClock = new();
    private Task<bool>? _ready;
    private CoreWebView2? _core;

    /// <summary>The current page's document, UTF-8, answered once per load of the host's own.</summary>
    private byte[]? _document;

    /// <summary>The host's own loads of <see cref="PageUrl"/> not yet started: one per <c>Navigate</c>, each used up by
    /// its NavigationStarting (a count, as on the Mac: a superseded load may still start first).</summary>
    private int _expectedLoads;

    /// <summary>The allowed load's document request is still to be answered.</summary>
    private bool _serveDocument;

    private ulong _pageNavigationId;
    private bool _isLoaded;

    /// <summary>A load waits for its first measurement (<see cref="LastLoadToMeasuredMs"/>, the reveal).</summary>
    private bool _loadPending;

    private TaskCompletionSource? _loadDone;
    private HostedHtmlPatch _patch = new();
    private bool _isMeasuring;
    private bool _measureAgain;
    private int _widthRetries;

    /// <summary>The last wheel scroll asked of the outer ScrollViewer: its target, and the offset it started from (a
    /// next notch before the view moved builds on the target, so fast notches add up).</summary>
    private ScrollViewer? _wheelOuter;
    private double _wheelFrom;
    private double _wheelTarget;

    /// <summary>Re-anchoring: the ScrollViewer followed, the XamlRoot whose scale sets <see cref="MaxViewDip"/>, the
    /// anchor wanted next (null: none), the anchor headed for (<see cref="AnchorTop"/> when idle), one shift in flight,
    /// the shift by a translateY once window.scrollTo did not take, and the load the shift belongs to.</summary>
    private ScrollViewer? _anchorScroller;
    private XamlRoot? _xamlRoot;
    private double? _anchorWanted;
    private double _anchorGoal;
    private bool _anchoring;
    private bool _shiftByTransform;
    private int _documentGeneration;

    /// <summary>The document's scrollHeight as last read (null: not yet, or a new load); with the scroll shift, the
    /// greatest anchor is it minus <see cref="MaxViewDip"/>, which can be less than the measured height's.</summary>
    private double? _scrollHeight;
    private bool _followsScroll = true;
    private bool _layoutCheckPending;
    private ScrollViewer? _outerScrollViewer;

    private int _requestsSeen;
    private int _documentsServed;
    private int _requestsDenied;
    private int _navigationsStarted;
    private int _navigationsCancelled;
    private int _frameNavigationsCancelled;
    private int _newWindowsCancelled;
    private int _linksHandedOff;
    private int _wheelForwarded;

    public HostedHtmlView()
    {
        _web = new WebView2 { Opacity = 0 };
        _web.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnWheel), handledEventsToo: true);
        Content = _web;
        Height = MinimumHeight;
        SizeChanged += OnSizeChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>The page's height in DIPs at the current width; null until it is first measured.</summary>
    public double? ContentHeight { get; private set; }

    /// <summary>The page's slots (the measuring script's filter) by id, in DIPs from the view's top left.</summary>
    public IReadOnlyDictionary<string, Rect> SlotRects { get; private set; } = new Dictionary<string, Rect>();

    /// <summary>The page's <c>devicePixelRatio</c> at the last measurement (the display scale; the page is never
    /// zoomed, so a CSS px is a DIP).</summary>
    public double DevicePixelRatio { get; private set; } = 1;

    /// <summary>Milliseconds from the last <see cref="LoadAsync"/> call to its first measurement; null before.</summary>
    public double? LastLoadToMeasuredMs { get; private set; }

    /// <summary>Why the last load or measurement gave nothing (an error's type or status, never page content); null
    /// after a good one.</summary>
    public string? LastMeasureError { get; private set; }

    /// <summary>No usable WebView2 Runtime (not installed, or it did not start): the page cannot show.</summary>
    public bool IsRuntimeMissing { get; private set; }

    /// <summary>The ScrollViewer a vertical wheel over the page scrolls and whose visible band the WebView2 follows;
    /// null: the nearest ancestor one.</summary>
    public ScrollViewer? OuterScrollViewer
    {
        get => _outerScrollViewer;
        set
        {
            _outerScrollViewer = value;
            if (IsLoaded)
                AttachScroller();
        }
    }

    /// <summary>The WebView2's greatest height in DIPs: floor(<see cref="MaxViewPx"/> / the XamlRoot's scale).</summary>
    public double MaxViewDip { get; private set; } = MaxViewPx;

    /// <summary>The WebView2's top in the page (DIPs), and how far the document is shifted up to match; 0 for a page
    /// no taller than <see cref="MaxViewDip"/>.</summary>
    public double AnchorTop { get; private set; }

    /// <summary>How the document was last shifted: <c>scroll</c> (window.scrollTo) or <c>transform</c> (translateY on
    /// the body, when the scroll did not take); null before the first shift.</summary>
    public string? ShiftMethod { get; private set; }

    /// <summary>Shifts applied (the WebView2 moved to a new <see cref="AnchorTop"/>).</summary>
    public int ReAnchors { get; private set; }

    /// <summary>Milliseconds of the last re-anchor, from its first shift request to the WebView2 moved.</summary>
    public double? LastReAnchorMs { get; private set; }

    /// <summary>A shift is in flight or wanted.</summary>
    public bool IsReAnchoring => _anchoring || _anchorWanted is not null;

    /// <summary>Whether the WebView2 follows <see cref="OuterScrollViewer"/>'s visible band (the shown page); false
    /// keeps its anchor (a parked page). Set to true, it re-checks after the next layout pass.</summary>
    public bool FollowsScroll
    {
        get => _followsScroll;
        set
        {
            if (_followsScroll == value)
                return;
            _followsScroll = value;
            if (value)
                CheckAnchorAfterLayout();
        }
    }

    public HostedHtmlCounters Counters => new(
        _requestsSeen, _documentsServed, _requestsDenied, _navigationsStarted, _navigationsCancelled,
        _frameNavigationsCancelled, _newWindowsCancelled, _linksHandedOff, _wheelForwarded);

    /// <summary>After every measurement, with the new height and slots already set.</summary>
    public event EventHandler? Measured;

    /// <summary>Once, when the page turns out not to be able to show (<see cref="IsRuntimeMissing"/>).</summary>
    public event EventHandler? RuntimeMissing;

    /// <summary>
    /// Shows <paramref name="html"/> (the body's markup) with <paramref name="stylesheet"/> (Histq's own, after the base
    /// rules), completing once the page is loaded and its first measurement ran (a failed one leaves
    /// <see cref="LastMeasureError"/>), or its load failed (the same), or a newer load replaced it, or no runtime
    /// (<see cref="IsRuntimeMissing"/>). The document is encoded off the UI thread. A page loaded while the view has no
    /// width shows at once and is measured, ending the wait, on its first width change.
    /// </summary>
    public async Task LoadAsync(string html, string stylesheet = "")
    {
        _loadClock.Restart();
        _loadDone?.TrySetResult();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _loadDone = done;
        if (!await EnsureCoreAsync() || _core is null)
        {
            done.TrySetResult();
            return;
        }

        byte[] document = await Task.Run(() => Encoding.UTF8.GetBytes(Document(html, stylesheet)));
        if (_loadDone != done)
            return;
        _document = document;
        _isLoaded = false;
        _loadPending = true;
        _expectedLoads++;
        _core.Navigate(PageUrl);
        await done.Task;
    }

    /// <summary>Closes the page's WebView2 for good (a page evicted from <see cref="HtmlSlotLayer"/>'s parked pages):
    /// a load in flight ends its wait and never navigates, and a later load or measurement does nothing.</summary>
    public void Close()
    {
        _ready = Task.FromResult(false);
        _core = null;
        _isLoaded = false;
        _loadPending = false;
        _loadDone?.TrySetResult();
        _loadDone = null;
        _anchorWanted = null;
        DetachScroller();
        _web.Close();
    }

    /// <summary>Applies <paramref name="patch"/> (and with every later measurement) and measures again.</summary>
    public void Patch(HostedHtmlPatch patch)
    {
        _patch = patch;
        Measure();
    }

    /// <summary>The full document: the policy first, before anything the body could add, then the base rules and
    /// <paramref name="stylesheet"/>.</summary>
    internal static string Document(string body, string stylesheet) =>
        "<!DOCTYPE html><html><head><meta http-equiv=\"Content-Security-Policy\" content=\"" + ContentSecurityPolicy
        + "\"><meta charset=\"utf-8\"><style>html, body { margin: 0; padding: 0; overflow: hidden; }" + stylesheet
        + "</style></head><body>" + body + "</body></html>";

    private Task<bool> EnsureCoreAsync() => _ready ??= StartAsync();

    /// <summary>Starts the page's WebView2, InPrivate, on the shared environment, and locks it down before its first
    /// navigation.</summary>
    private async Task<bool> StartAsync()
    {
        if (!IsRuntimeAvailable())
        {
            SetRuntimeMissing();
            return false;
        }

        try
        {
            CoreWebView2Environment environment = await SharedEnvironmentAsync();
            CoreWebView2ControllerOptions options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await _web.EnsureCoreWebView2Async(environment, options);
            _core = _web.CoreWebView2;
            LockDown(_core);
            return true;
        }
        catch (Exception e)
        {
            // A runtime that is missing (HRESULT file not found) or does not start: the caller's card either way.
            LastMeasureError = "WebView2 did not start: " + e.GetType().Name
                + (e.HResult == RuntimeNotFound ? " (runtime not found)" : "");
            SetRuntimeMissing();
            return false;
        }
    }

    /// <summary>The WinRT projection has no WebView2RuntimeNotFoundException: a missing runtime is an exception
    /// (HRESULT file not found) or an empty version.</summary>
    private static bool IsRuntimeAvailable()
    {
        try
        {
            return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void SetRuntimeMissing()
    {
        if (IsRuntimeMissing)
            return;
        IsRuntimeMissing = true;
        RuntimeMissing?.Invoke(this, EventArgs.Empty);
    }

    private static Task<CoreWebView2Environment> SharedEnvironmentAsync()
    {
        if (s_environment is { IsFaulted: false, IsCanceled: false } running)
            return running;
        s_environment = CreateEnvironmentAsync();
        return s_environment;
    }

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        var options = new CoreWebView2EnvironmentOptions();
        if (AdditionalBrowserArguments.Length > 0)
            options.AdditionalBrowserArguments = AdditionalBrowserArguments;
        return await CoreWebView2Environment.CreateWithOptionsAsync(null, UserDataFolder(), options);
    }

    /// <summary><c>%LOCALAPPDATA%\Histq\WebView2</c>; <c>&lt;stateDir&gt;\WebView2</c> under <c>-HistqStateDir</c> (or
    /// <c>HISTQ_DATA_ROOT</c>), so a probe run and the persistent profile never share one.</summary>
    private static string UserDataFolder()
    {
        StatePaths paths = ((App)Application.Current).StatePaths;
        return paths.IsStateDirMode
            ? Path.Combine(paths.Root, "WebView2")
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Histq", "WebView2");
    }

    private void LockDown(CoreWebView2 core)
    {
        CoreWebView2Settings settings = core.Settings;
        settings.IsScriptEnabled = false;
        settings.IsWebMessageEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsReputationCheckingRequired = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsSwipeNavigationEnabled = false;

        core.AddWebResourceRequestedFilter(
            "*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += OnWebResourceRequested;
        core.NavigationStarting += OnNavigationStarting;
        core.FrameNavigationStarting += OnFrameNavigationStarting;
        core.NewWindowRequested += OnNewWindowRequested;
        core.DownloadStarting += OnDownloadStarting;
        core.NavigationCompleted += OnNavigationCompleted;
    }

    /// <summary>The allowed load's document, once; an empty 403 for everything else.</summary>
    private void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        _requestsSeen++;
        CoreWebView2Environment environment = sender.Environment;
        CoreWebView2WebResourceRequest request = e.Request;
        if (_serveDocument && _document is { } document
            && e.ResourceContext == CoreWebView2WebResourceContext.Document
            && string.Equals(request.Uri, PageUrl, StringComparison.Ordinal)
            && string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            _serveDocument = false;
            _documentsServed++;
            e.Response = environment.CreateWebResourceResponse(
                new MemoryStream(document, writable: false).AsRandomAccessStream(), 200, "OK", DocumentHeaders);
            return;
        }

        _requestsDenied++;
        e.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
    }

    /// <summary>Only the host's own load of <see cref="PageUrl"/> goes ahead; a user's click on a web link goes to the
    /// default browser; everything else (other schemes, forms, refreshes, redirects) is cancelled.</summary>
    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs e)
    {
        _navigationsStarted++;
        // IsUserInitiated is not checked here: WebView2 reports the host's own Navigate call as user initiated
        // (measured in the VM: every host load was cancelled with that check).
        if (_expectedLoads > 0 && !e.IsRedirected
            && string.Equals(e.Uri, PageUrl, StringComparison.Ordinal))
        {
            _expectedLoads--;
            _serveDocument = true;
            _pageNavigationId = e.NavigationId;
            return;
        }

        e.Cancel = true;
        _navigationsCancelled++;
        if (e.IsUserInitiated)
            HandOff(e.Uri);
    }

    /// <summary>Frames never load.</summary>
    private void OnFrameNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs e)
    {
        _navigationsStarted++;
        e.Cancel = true;
        _frameNavigationsCancelled++;
    }

    /// <summary>No window is ever made; a user's click on a <c>target="_blank"</c> web link goes to the browser.</summary>
    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        _newWindowsCancelled++;
        if (e.IsUserInitiated)
            HandOff(e.Uri);
    }

    private void OnDownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs e)
    {
        e.Cancel = true;
        e.Handled = true;
    }

    /// <summary>An http(s) link to the default browser (<see cref="BrowserLaunch"/>); a link of the page's own origin
    /// (a relative or fragment link, which resolves there, where on the Mac's about:blank it had no web scheme) and
    /// every other scheme are dropped.</summary>
    private void HandOff(string uri)
    {
        if (WebLink.WebUri(uri) is not { } web || string.Equals(web.Host, PageHost, StringComparison.OrdinalIgnoreCase))
            return;
        if (BrowserLaunch.Open(web.AbsoluteUri))
            _linksHandedOff++;
    }

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.NavigationId != _pageNavigationId)
            return;
        if (!e.IsSuccess)
        {
            // A load replaced by a newer one of the host's own ends cancelled: the newer one finishes the wait.
            if (_expectedLoads > 0)
                return;
            LastMeasureError = "load failed: " + e.WebErrorStatus.ToString();
            FinishLoad();
            return;
        }

        _isLoaded = true;
        _widthRetries = 0;
        // A new document starts unshifted; a shift still in flight for the old one is dropped.
        _documentGeneration++;
        _anchorWanted = null;
        _scrollHeight = null;
        AnchorTop = 0;
        _anchorGoal = 0;
        UpdateFrame();
        if (ActualWidth <= 0)
        {
            // No width yet (laid out later): every word would be on its own line. Shown now, measured on its first
            // width change.
            _web.Opacity = 1;
            return;
        }

        Measure();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Height changes follow the measurement itself; only a new width reflows the text.
        if (e.NewSize.Width == e.PreviousSize.Width)
            return;
        _widthRetries = 0;
        Measure();
    }

    /// <summary>Measures the loaded page with the patch applied; one at a time, a request meanwhile (a window resized
    /// frame by frame) runs once after it. A page whose viewport has not taken the view's width yet (0, or more than
    /// 1 px off: the browser resizes on its own schedule) is measured again, at most <see cref="WidthRetries"/> times in
    /// a row, the last result then taken as it is. A load's first attempt, good or not, ends its wait and shows it (as
    /// the Mac reveals after its first measurement).</summary>
    private async void Measure()
    {
        if (!_isLoaded || _core is null || ActualWidth <= 0)
            return;
        if (_isMeasuring)
        {
            _measureAgain = true;
            return;
        }

        _isMeasuring = true;
        string? result = null;
        try
        {
            string script = "(() => {\nconst {heights, collapsed, editing, shown} = " + PatchJson(_patch) + ";\n"
                + MeasureBody + "\n})()";
            result = await _core.ExecuteScriptAsync(script);
        }
        catch (Exception e)
        {
            LastMeasureError = "measure failed: " + e.GetType().Name;
        }
        finally
        {
            _isMeasuring = false;
        }

        bool retry = result is not null && Apply(result, final: _widthRetries >= WidthRetries);
        if (retry)
        {
            _widthRetries++;
        }
        else
        {
            _widthRetries = 0;
            FinishLoad();
        }

        if (_measureAgain || retry)
        {
            _measureAgain = false;
            Measure();
        }
    }

    /// <summary>Takes the script's result; true when the page's width is not the view's yet and
    /// <paramref name="final"/> is false (measured again).</summary>
    private bool Apply(string result, bool final)
    {
        if (string.IsNullOrEmpty(result) || string.Equals(result, "null", StringComparison.Ordinal))
        {
            LastMeasureError = "measure returned null";
            return false;
        }

        using JsonDocument json = JsonDocument.Parse(result);
        JsonElement page = json.RootElement;
        if (page.ValueKind != JsonValueKind.Object
            || !page.TryGetProperty("height", out JsonElement heightValue)
            || !heightValue.TryGetDouble(out double height) || height <= 0)
        {
            LastMeasureError = "measure returned no height";
            return false;
        }

        if (!final && Number(page, "width") is { } width && (width == 0 || Math.Abs(width - ActualWidth) > 1))
            return true;

        var slots = new Dictionary<string, Rect>(StringComparer.Ordinal);
        if (page.TryGetProperty("slots", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement slot in list.EnumerateArray())
            {
                if (slot.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String
                    && id.GetString() is { } name
                    && Number(slot, "x") is { } x && Number(slot, "y") is { } y
                    && Number(slot, "w") is { } w && Number(slot, "h") is { } h)
                    slots[name] = new Rect(x, y, Math.Max(0, w), Math.Max(0, h));
            }
        }

        if (Number(page, "dpr") is { } dpr && dpr > 0)
            DevicePixelRatio = dpr;
        // The WebView2 sits where the document's shift says (the browser clamps a scroll on a shorter page), unless a
        // shift is in flight (it moves the WebView2 itself).
        if (Number(page, "scrollHeight") is { } scrollHeight && double.IsFinite(scrollHeight))
            _scrollHeight = scrollHeight;
        if (!_anchoring && Number(page, "shift") is { } shift && double.IsFinite(shift)
            && Math.Abs(shift - AnchorTop) > 0.5)
        {
            AnchorTop = shift;
            _anchorGoal = shift;
        }

        ContentHeight = height;
        Height = height;
        UpdateFrame();
        SlotRects = slots;
        LastMeasureError = null;
        if (_loadPending)
            LastLoadToMeasuredMs = _loadClock.Elapsed.TotalMilliseconds;
        Measured?.Invoke(this, EventArgs.Empty);
        CheckAnchor(null);
        return false;
    }

    /// <summary>The WebView2 as tall as the page (stretched, as before any anchoring) while the page fits
    /// <see cref="MaxViewDip"/> unshifted; else <see cref="MaxViewDip"/> tall at <see cref="AnchorTop"/>.</summary>
    private void UpdateFrame()
    {
        bool bounded = ContentHeight > MaxViewDip || AnchorTop > 0;
        _web.VerticalAlignment = bounded ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        _web.Height = bounded ? MaxViewDip : double.NaN;
        _web.Margin = bounded ? new Thickness(0, AnchorTop, 0, 0) : default;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (XamlRoot != _xamlRoot)
        {
            if (_xamlRoot is not null)
                _xamlRoot.Changed -= OnXamlRootChanged;
            _xamlRoot = XamlRoot;
            if (_xamlRoot is not null)
                _xamlRoot.Changed += OnXamlRootChanged;
        }

        UpdateMaxView();
        AttachScroller();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // A move to another parent can unload the old place after the new one loaded.
        if (IsLoaded)
            return;
        DetachScroller();
        if (_xamlRoot is not null)
            _xamlRoot.Changed -= OnXamlRootChanged;
        _xamlRoot = null;
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs e) => UpdateMaxView();

    /// <summary>The XamlRoot's rasterization scale (1 before the view is in a tree).</summary>
    private double RootScale => _xamlRoot is { RasterizationScale: > 0 } root ? root.RasterizationScale : 1;

    /// <summary><see cref="MaxViewDip"/> at the XamlRoot's scale; on a change, the frame and the anchor again.</summary>
    private void UpdateMaxView()
    {
        double max = Math.Floor(MaxViewPx / RootScale);
        if (max == MaxViewDip)
            return;
        MaxViewDip = max;
        UpdateFrame();
        CheckAnchor(null);
    }

    /// <summary>Follows the visible band of <see cref="OuterScrollViewer"/> (else the nearest ancestor one).</summary>
    private void AttachScroller()
    {
        ScrollViewer? outer = OuterScrollViewer ?? AncestorScrollViewer();
        if (outer == _anchorScroller)
            return;
        DetachScroller();
        _anchorScroller = outer;
        if (outer is null)
            return;
        outer.ViewChanging += OnOuterViewChanging;
        outer.ViewChanged += OnOuterViewChanged;
        outer.SizeChanged += OnOuterSizeChanged;
        CheckAnchor(null);
    }

    private void DetachScroller()
    {
        if (_anchorScroller is not { } outer)
            return;
        outer.ViewChanging -= OnOuterViewChanging;
        outer.ViewChanged -= OnOuterViewChanged;
        outer.SizeChanged -= OnOuterSizeChanged;
        _anchorScroller = null;
    }

    private void OnOuterViewChanging(object? sender, ScrollViewerViewChangingEventArgs e) =>
        CheckAnchor(e.NextView.VerticalOffset);

    private void OnOuterViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => CheckAnchor(null);

    private void OnOuterSizeChanged(object sender, SizeChangedEventArgs e) => CheckAnchor(null);

    private void CheckAnchorAfterLayout()
    {
        if (_layoutCheckPending)
            return;
        _layoutCheckPending = true;
        LayoutUpdated += OnLayoutChecked;
    }

    private void OnLayoutChecked(object? sender, object e)
    {
        LayoutUpdated -= OnLayoutChecked;
        _layoutCheckPending = false;
        CheckAnchor(null);
    }

    /// <summary>
    /// Keeps the WebView2 around the visible band (at the outer ScrollViewer's <paramref name="offset"/>, null: its
    /// offset now): the anchor stays while the band is inside [anchor + m, anchor + <see cref="MaxViewDip"/> - m]
    /// (m one viewport height, at most what centring leaves; no margin at either end of the page), else moves to
    /// centre the band. A page that fits goes back to anchor 0. Only while <see cref="FollowsScroll"/>.
    /// </summary>
    private void CheckAnchor(double? offset)
    {
        if (!_followsScroll || !_isLoaded || _core is null || ContentHeight is not { } height)
            return;
        double goal;
        if (height <= MaxViewDip)
        {
            goal = 0;
        }
        else
        {
            if (VisibleBand(offset) is not { } band || band.Top + band.Height <= 0 || band.Top >= height)
                return;
            double max = MaxAnchor(height);
            goal = Math.Min(_anchorGoal, max);
            double margin = Math.Max(0, Math.Min(band.Height, (MaxViewDip - band.Height) / 2));
            // Within a DIP of an end counts as there: a scroll read back can stop short by its rounding.
            double low = goal <= 1 ? double.NegativeInfinity : goal + margin;
            double high = goal >= max - 1 ? double.PositiveInfinity : goal + MaxViewDip - margin;
            if (band.Top < low || band.Top + band.Height > high)
            {
                double scale = RootScale;
                double centred = band.Top - (MaxViewDip - band.Height) / 2;
                // On a whole physical px, so the WebView2's offset and the document's shift round alike.
                goal = Math.Clamp(Math.Round(centred * scale) / scale, 0, max);
            }

            // A goal within a DIP of the anchor is the anchor (no shift that the read back would undo again).
            if (!IsReAnchoring && Math.Abs(goal - AnchorTop) <= 1)
                goal = AnchorTop;
        }

        if (Math.Abs(goal - _anchorGoal) < 0.01 && (IsReAnchoring || Math.Abs(goal - AnchorTop) < 0.01))
            return;
        _anchorGoal = goal;
        _anchorWanted = goal;
        if (!_anchoring)
            ReAnchor();
    }

    /// <summary>The greatest anchor for a page <paramref name="height"/> tall: its height less the WebView2's, and
    /// with the scroll shift no more than where the document's scroll stops (its scrollHeight less the WebView2's
    /// height), so the anchor at the page's end is the scroll the page really reaches.</summary>
    private double MaxAnchor(double height)
    {
        double max = height - MaxViewDip;
        if (!_shiftByTransform && _scrollHeight is { } scrollHeight && scrollHeight - MaxViewDip >= max - EndSlack)
            max = Math.Min(max, scrollHeight - MaxViewDip);
        return Math.Max(0, max);
    }

    /// <summary>The outer ScrollViewer's viewport in this view's coordinates (top, height); null without one.</summary>
    private (double Top, double Height)? VisibleBand(double? offset)
    {
        if (_anchorScroller is not { Content: UIElement content } outer || outer.ViewportHeight <= 0)
            return null;
        double top;
        try
        {
            // The layout offset inside the scrolled content, which the scroll itself never changes.
            top = TransformToVisual(content).TransformPoint(new Point(0, 0)).Y;
        }
        catch (Exception)
        {
            return null;
        }

        return ((offset ?? outer.VerticalOffset) - top, outer.ViewportHeight);
    }

    /// <summary>Applies the wanted anchors one at a time, the latest wanted next: the document's shift first (awaited),
    /// then the WebView2 moved to the shift the page reports, in the same UI turn.</summary>
    private async void ReAnchor()
    {
        _anchoring = true;
        _anchorClock.Restart();
        bool failed = false;
        try
        {
            while (_anchorWanted is { } target && _core is { } core)
            {
                _anchorWanted = null;
                int generation = _documentGeneration;
                double? shift = await ShiftAsync(core, target);
                failed = shift is null;
                if (shift is not { } applied || _core != core || generation != _documentGeneration)
                    continue;
                AnchorTop = applied;
                UpdateFrame();
                ReAnchors++;
                LastReAnchorMs = _anchorClock.Elapsed.TotalMilliseconds;
                _anchorClock.Restart();
            }
        }
        finally
        {
            _anchoring = false;
            _anchorGoal = AnchorTop;
        }

        // A band that moved on while the last shift ran (after a failed shift, the next scroll tries again).
        if (!failed)
            CheckAnchor(null);
    }

    /// <summary>
    /// Shifts the document up by <paramref name="target"/> DIPs: window.scrollTo, read back with the document's
    /// scrollHeight (overflow hidden may refuse the scroll; the page's end may stop it short). The scroll counts as
    /// taken when it reached the target, or where the document's end stops it within <see cref="EndSlack"/> of the
    /// target; the shift is then the scroll read back, never the target. Otherwise a translateY on the body from then
    /// on (the scroll reset to 0). Gives the shift the page now has; null when the script failed.
    /// </summary>
    private async Task<double?> ShiftAsync(CoreWebView2 core, double target)
    {
        string y = target.ToString("0.###", CultureInfo.InvariantCulture);
        try
        {
            if (!_shiftByTransform)
            {
                string scrolled = await core.ExecuteScriptAsync(
                    "(() => { document.body.style.transform = ''; window.scrollTo(0, " + y + "); "
                    + "return {y: scrollY, end: document.scrollingElement.scrollHeight - innerHeight, "
                    + "scrollHeight: document.scrollingElement.scrollHeight}; })()");
                if (ReadScroll(scrolled) is { } read)
                {
                    _scrollHeight = read.ScrollHeight;
                    // Where the scroll should have stopped: the target, or the document's end before it.
                    double reachable = Math.Max(0, Math.Min(target, read.End));
                    if (target <= 0
                        || (Math.Abs(read.Y - reachable) <= 1 && reachable >= target - EndSlack))
                    {
                        if (target > 0)
                            ShiftMethod = "scroll";
                        return read.Y;
                    }
                }

                _shiftByTransform = true;
            }

            await core.ExecuteScriptAsync("(() => { window.scrollTo(0, 0); document.body.style.transform = "
                + (target > 0 ? "'translateY(-" + y + "px)'" : "''") + "; return 0; })()");
            if (target > 0)
                ShiftMethod = "transform";
            return target;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Ends a load's wait after its first measurement attempt and shows the page.</summary>
    private void FinishLoad()
    {
        if (!_loadPending)
            return;
        _loadPending = false;
        _web.Opacity = 1;
        _loadDone?.TrySetResult();
    }

    /// <summary>The scroll script's <c>{y, end, scrollHeight}</c>; null for anything else.</summary>
    private static (double Y, double End, double ScrollHeight)? ReadScroll(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement e = document.RootElement;
            return e.ValueKind == JsonValueKind.Object && Number(e, "y") is { } y && Number(e, "end") is { } end
                && Number(e, "scrollHeight") is { } scrollHeight
                ? (y, end, scrollHeight)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.TryGetDouble(out double number) ? number : null;

    /// <summary>The patch as the script's <c>{heights, collapsed, editing, shown}</c>, every name always there (a
    /// missing one throws, and the page is never measured); a height that is not a finite number is left out.</summary>
    private static string PatchJson(HostedHtmlPatch patch)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("heights");
            foreach ((string id, double height) in patch.SlotHeights)
            {
                if (double.IsFinite(height))
                    writer.WriteNumber(id, height);
            }

            writer.WriteEndObject();
            writer.WriteStartObject("collapsed");
            foreach ((string id, bool on) in patch.Collapsed)
                writer.WriteBoolean(id, on);
            writer.WriteEndObject();
            writer.WriteStartArray("editing");
            foreach (string id in patch.Editing.Order(StringComparer.Ordinal))
                writer.WriteStringValue(id);
            writer.WriteEndArray();
            writer.WriteStartArray("shown");
            foreach (string id in patch.Shown.Order(StringComparer.Ordinal))
                writer.WriteStringValue(id);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    /// <summary>A vertical wheel over the page scrolls the outer ScrollViewer (the page never scrolls); a horizontal or
    /// Shift wheel stays with the page, where only a table too wide for it scrolls sideways.</summary>
    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        PointerPointProperties properties = e.GetCurrentPoint(_web).Properties;
        if (properties.IsHorizontalMouseWheel || e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift))
            return;
        if ((OuterScrollViewer ?? AncestorScrollViewer()) is not { } outer)
            return;
        double from = outer == _wheelOuter && outer.VerticalOffset == _wheelFrom ? _wheelTarget : outer.VerticalOffset;
        double target = Math.Clamp(from - properties.MouseWheelDelta / 120.0 * WheelStep, 0, outer.ScrollableHeight);
        _wheelOuter = outer;
        _wheelFrom = outer.VerticalOffset;
        _wheelTarget = target;
        outer.ChangeView(null, target, null, disableAnimation: true);
        _wheelForwarded++;
        e.Handled = true;
    }

#if HISTQ_QA
    /// <summary>QA (<c>-HistqHtmlRun</c>): the WebView2 element (its laid-out box is what is on screen).</summary>
    internal FrameworkElement QaWebView => _web;

    /// <summary>QA (<c>-HistqHtmlRun</c>): runs <paramref name="script"/> as the host does its measuring script (page
    /// script stays off) and gives its JSON result; null before the page's WebView2 started or after
    /// <see cref="Close"/>.</summary>
    internal async Task<string?> QaEvaluateAsync(string script) =>
        _core is { } core ? await core.ExecuteScriptAsync(script) : null;

    /// <summary>QA (<c>-HistqHtmlRun</c>): the page's preview (CapturePreviewAsync) as a PNG written to
    /// <paramref name="stream"/>; false before the page's WebView2 started or after <see cref="Close"/>.</summary>
    internal async Task<bool> QaCapturePngAsync(Windows.Storage.Streams.IRandomAccessStream stream)
    {
        if (_core is not { } core)
            return false;
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        return true;
    }
#endif

    private ScrollViewer? AncestorScrollViewer()
    {
        for (DependencyObject? parent = VisualTreeHelper.GetParent(this); parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollViewer viewer)
                return viewer;
        }

        return null;
    }
}
