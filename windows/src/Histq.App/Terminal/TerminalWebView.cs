// Mac: SwiftTerm's TerminalView in App/Terminal/TerminalPanel.swift at ee39bcc. Here the cells are xterm.js 6.0.0
// (vendored, Terminal/Assets/THIRD-PARTY-NOTICES.txt) in a WebView2 page (Microsoft.Web.WebView2 1.0.3719.77, WinUI's
// WebView2 control), fed with the owner's shell output.
//
// The page is locked down (README Security, "The terminal page"): its own environment and user-data folder (never
// HostedHtmlView's), the same proxy-block switches, InPrivate; one fixed origin (PageUrl, under the reserved .invalid
// name) served only by WebResourceRequested from embedded resources with a CSP header, every other request answered
// 403 and counted; navigation away, new windows, frames, downloads, permissions and external schemes refused; DevTools,
// the default context menu, the status bar and browser accelerator keys off (QA probes use the DevTools protocol, which
// needs no DevTools UI). Host -> page messages are JSON data only (output as plain string chunks), never script; page
// -> host messages pass an allow-list with size caps and an origin check, anything else is dropped and counted.
//
// Output path: AppendOutput (any thread) queues bytes; the UI thread (reached at High priority) posts a chunk at once
// when the view is idle (CompositionTarget.Rendering not hooked), then hooks Rendering and posts at most one chunk per
// frame while output waits (so at most one extra post per frame), at most 64 KB each, decoded by one stateful UTF-8
// decoder.
// The page acks each chunk after xterm's write callback; above 1 MB not acked the owner's reader is paused, below
// 256 KB resumed. A view that is not live (not ready, not shown, unloaded or closed) takes no output, sends nothing,
// never pauses the reader and resumes a paused one: the owner keeps the bytes and replays them.
using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace Histq.App.Terminal;

/// <summary>The terminal page's preferences (<c>PrefKey.Terminal*</c>): font family (empty: Cascadia Mono, then
/// Consolas), size in DIPs, cursor (<c>block</c>, <c>underline</c> or <c>bar</c>, never blinking), scrollback lines and
/// whether bold output keeps its bold weight and bright colour.</summary>
internal sealed record TerminalViewOptions(
    string FontFamily, double FontSize, string CursorStyle, int Scrollback, bool BoldText)
{
    public static TerminalViewOptions Default { get; } = new("", 12, "block", 10000, false);
}

/// <summary>
/// One terminal page. <see cref="LoadAsync"/> loads a fresh page; it raises <see cref="Ready"/> once built and
/// <see cref="ReplayDone"/> once the replay (if any: <see cref="AppendOutput"/> then <see cref="EndReplay"/>) is
/// parsed; page input is dropped until then (<see cref="ReplayInputDropped"/>), so the page's answers to replayed
/// terminal queries never reach the shell. Events come on the UI thread. UI thread, except
/// <see cref="AppendOutput"/> and <see cref="IsLive"/>.
/// </summary>
internal sealed partial class TerminalWebView : UserControl
{
    /// <summary>The page's fixed origin and document. <c>.invalid</c> is reserved (RFC 6761): never resolved.</summary>
    public const string PageUrl = "https://histq-terminal.invalid/";

    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; "
        + "connect-src 'none'; frame-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'";

    private const string ResourcePrefix = "Histq.Terminal.";
    private const int MaxPostBytes = 64 * 1024;
    private const long HighWater = 1024 * 1024;
    private const long LowWater = 256 * 1024;
    private const int MaxInputBytes = 64 * 1024;
    private const int MaxCopyChars = 1024 * 1024;
    private const int MaxLinkChars = 8 * 1024;
    private const int MaxMessageChars = 8 * 1024 * 1024;
    private const int MaxGridSize = 1000;

    /// <summary>The page's files: URL path under <see cref="PageUrl"/>, embedded resource (csproj LogicalName
    /// <c>Histq.Terminal.&lt;file&gt;</c>), content type.</summary>
    private static readonly (string Path, string File, string Type)[] s_files =
    [
        ("", "terminal.html", "text/html"),
        ("terminal.js", "terminal.js", "text/javascript"),
        ("xterm.js", "xterm.js", "text/javascript"),
        ("xterm.css", "xterm.css", "text/css"),
        ("addon-fit.js", "addon-fit.js", "text/javascript"),
        ("addon-webgl.js", "addon-webgl.js", "text/javascript"),
        ("addon-web-links.js", "addon-web-links.js", "text/javascript"),
    ];

    private static readonly JsonWriterOptions s_writerOptions =
        new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonDocumentOptions s_readerOptions = new() { MaxDepth = 4 };

    /// <summary>One environment for every terminal page; recreated after a failed start or a browser exit.</summary>
    private static Task<CoreWebView2Environment>? s_environment;

    private static Task<Dictionary<string, (byte[] Body, string Headers)>>? s_assetsLoad;
    private static Dictionary<string, (byte[] Body, string Headers)>? s_assets;

    private readonly WebView2 _web;
    private readonly DispatcherQueue _dispatcher;

    /// <summary>Guards the output queue, the decoder, the in-flight count, the generation and the pause state, which
    /// <see cref="AppendOutput"/> reaches from the reader thread; pause and resume are called under it, in order.</summary>
    private readonly Lock _gate = new();

    private readonly Decoder _decoder = new UTF8Encoding(false, false).GetDecoder();
    private readonly Queue<byte[]> _pending = new();
    private int _headOffset;
    private long _pendingBytes;
    private long _postedUnacked;

    /// <summary>Output chunks carry it and acks echo it; a drop starts a new one, so a late ack of a dropped page state
    /// changes nothing.</summary>
    private int _generation;

    private bool _paused;
    private bool _flushQueued;
    private volatile bool _live;

    private bool _renderingHooked;
    private bool _replayEndPending;

    /// <summary>This page load's <c>replay-end</c> was posted: never again, since the page would answer a second
    /// <c>replay-done</c>, refused and counted as dropped.</summary>
    private bool _replayEndPosted;
    private Task<bool>? _started;
    private CoreWebView2? _core;
    private TerminalViewOptions _options = TerminalViewOptions.Default;
    private bool _replay;
    private int _expectedLoads;
    private ulong _pageNavigationId;
    private bool _initPosted;
    private bool _replacing;
    private bool _shown = true;
    private bool _inTree;
    private bool _closed;

    public TerminalWebView()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _web = new WebView2 { DefaultBackgroundColor = ColorHelper.FromArgb(255, 0x25, 0x25, 0x27) };
        Content = _web;
        Loaded += (_, _) =>
        {
            _inTree = IsLoaded;
            UpdateLive();
        };
        Unloaded += (_, _) =>
        {
            // A move to another parent can unload the old place after the new one loaded.
            _inTree = IsLoaded;
            UpdateLive();
        };
    }

    /// <summary>Called (under the output lock, from any thread) when more than 1 MB of output is not acked yet.</summary>
    public Action? PauseReading { get; set; }

    /// <summary>Called (under the output lock, from any thread) after <see cref="PauseReading"/> once the page caught
    /// up below 256 KB, or when the view stops being live.</summary>
    public Action? ResumeReading { get; set; }

    /// <summary>Whether the owner shows the view (a kept-alive layout of a tab not shown stays loaded but collapsed,
    /// which the control cannot see). Default true.</summary>
    public bool IsShown
    {
        get => _shown;
        set
        {
            _shown = value;
            UpdateLive();
        }
    }

    /// <summary>Ready, shown, loaded and not closed: only then is output taken (any thread).</summary>
    public bool IsLive => _live;

    public bool IsReady { get; private set; }

    public bool IsReplayDone { get; private set; }

    /// <summary>The page's grid as last reported (0 before its first fit).</summary>
    public short Columns { get; private set; }

    public short Rows { get; private set; }

    /// <summary>Output bytes posted to the current page since its load; bytes dropped when the view stopped being live
    /// are not counted (the owner's offset for a catch-up).</summary>
    public long PostedBytes { get; private set; }

    /// <summary>Requests answered 403: another origin, or a path or method of the page's origin it does not have.</summary>
    public int NonOriginRequests { get; private set; }

    /// <summary>Page messages refused: wrong origin, over a cap, not on the allow-list, malformed or out of order.</summary>
    public int DroppedMessages { get; private set; }

    /// <summary>Input messages dropped before <see cref="ReplayDone"/>.</summary>
    public int ReplayInputDropped { get; private set; }

    /// <summary>
    /// The page's own word (its last <c>focus-state</c>) that typed keys reach xterm: its textarea has the DOM focus and
    /// the page the OS keyboard focus. XAML's focus on the control (<see cref="HasFocus"/>) can read true while the
    /// WebView2's window does not have the Win32 focus. False until the page says so, and again after a load or while
    /// the view is not live.
    /// </summary>
    public bool PageHasFocus { get; private set; }

    /// <summary>The page is built (once per load); output is taken while it is also shown.</summary>
    public event Action? Ready;

    /// <summary>The replay is parsed (or there was none); input reaches <see cref="Input"/> from now on.</summary>
    public event Action? ReplayDone;

    /// <summary>Bytes for the shell (typed text as UTF-8, or the page's binary mouse reports), at most 64 KB each.</summary>
    public event Action<byte[]>? Input;

    /// <summary>The page's grid changed (columns, rows).</summary>
    public event Action<short, short>? Resized;

    /// <summary>Selected text to put on the clipboard (at most 1 M UTF-16 units).</summary>
    public event Action<string>? CopyRequested;

    /// <summary>A Ctrl+clicked http(s) link (<see cref="WebLink.WebUri"/>), for the default browser.</summary>
    public event Action<Uri>? OpenLinkRequested;

    /// <summary>An app key pressed in the page (a short ASCII name).</summary>
    public event Action<string>? ShortcutRequested;

    /// <summary>The page cannot show or is gone (no runtime, start failure, load failure, renderer or browser exit):
    /// a reason without page content. A fresh <see cref="TerminalWebView"/> is the way back.</summary>
    public event Action<string>? Failed;

    /// <summary>
    /// Loads a fresh page with <paramref name="options"/>; <paramref name="replay"/> true when the owner replays output
    /// after <see cref="Ready"/> and ends it with <see cref="EndReplay"/>, false for a page with nothing to replay
    /// (input flows at once). The environment, the core and the assets are made asynchronously.
    /// </summary>
    public async Task LoadAsync(TerminalViewOptions options, bool replay)
    {
        _options = options;
        _replay = replay;
        // A loaded page being replaced can still post (a focus report) until the new one commits: ignored, as a
        // closed view's. A first load's page is not old, so its refused messages are still counted.
        _replacing |= _initPosted;
        _initPosted = false;
        _replayEndPosted = false;
        IsReady = false;
        IsReplayDone = false;
        PostedBytes = 0;
        SetPageFocus(false);
        UpdateLive();
        if (!await (_started ??= StartAsync()) || _core is null || _closed)
            return;
        _expectedLoads++;
        _core.Navigate(PageUrl);
    }

    /// <summary>
    /// Queues shell output for the page (any thread); false, taking nothing, when the view is not live (the owner keeps
    /// the bytes). Above 1 MB not acked it calls <see cref="PauseReading"/>.
    /// </summary>
    public bool AppendOutput(ReadOnlySpan<byte> bytes)
    {
        bool schedule;
        lock (_gate)
        {
            if (!_live)
                return false;
            if (bytes.IsEmpty)
                return true;
            _pending.Enqueue(bytes.ToArray());
            _pendingBytes += bytes.Length;
            if (!_paused && _pendingBytes + _postedUnacked > HighWater)
            {
                _paused = true;
                PauseReading?.Invoke();
            }

            schedule = !_flushQueued;
            _flushQueued = true;
        }

        if (schedule)
        {
            if (_dispatcher.HasThreadAccess)
                Flush();
            else if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.High, Flush))
                lock (_gate)
                    _flushQueued = false;
        }

        return true;
    }

    /// <summary>Ends the replay: once the output queued before it is parsed, the page answers with
    /// <see cref="ReplayDone"/>. Dropped if the view stops being live first (the owner replays again); posted at most
    /// once per page load.</summary>
    public void EndReplay()
    {
        if (!_live || IsReplayDone || _replayEndPosted)
            return;
        _replayEndPending = true;
        lock (_gate)
            _flushQueued = true;
        HookRendering();
    }

    /// <summary>Pastes <paramref name="text"/> (the clipboard, read by the owner) through the page's xterm, as typed
    /// input: bracketed when the program asked for it, its line endings made CR, sent in input messages under the 64 KB
    /// cap. False, sending nothing, before <see cref="ReplayDone"/> or for an empty text or one over 1 M UTF-16
    /// units, or for a text left empty once its control characters are dropped (<see cref="TerminalPaste.Safe"/>: tab, CR
    /// and LF stay; an ESC could end bracketed paste early and run the rest as typed commands).</summary>
    public bool Paste(string text)
    {
        if (_closed || !IsReplayDone || text.Length is 0 or > MaxCopyChars)
            return false;
        text = TerminalPaste.Safe(text);
        if (text.Length is 0)
            return false;
        Post(Message("paste", w => w.WriteString("data", text)));
        return true;
    }

    /// <summary>Applies changed preferences to the loaded page (no reload, the shell keeps running): only the options
    /// that differ from the page's are posted, nothing when none does. A page still loading gets them with its
    /// init.</summary>
    public void SetOptions(TerminalViewOptions options)
    {
        TerminalViewOptions before = _options;
        _options = options;
        if (_initPosted && options != before)
            Post(Message("setOptions", w => WriteOptions(w, options, before)));
    }

    /// <summary>
    /// The keyboard focus in <paramref name="root"/> is in a terminal page (the focused element is, or is inside, a
    /// <see cref="TerminalWebView"/>). Every app key handler (Accelerators, the title bar's lone Alt, the repo layout's
    /// Ctrl+F and Esc) leaves the key to the shell then, whether or not the WebView2 control forwards it into XAML
    /// routing; the app keys reach the app only as the page's <c>shortcut</c> messages (terminal.js onKey), so none
    /// runs twice.
    /// </summary>
    public static bool HasFocus(XamlRoot? root)
    {
        if (root is null)
            return false;
        for (var node = FocusManager.GetFocusedElement(root) as DependencyObject; node is not null;
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is TerminalWebView)
                return true;
        }

        return false;
    }

    /// <summary>Gives the page the keyboard focus: the WebView2 control (with <paramref name="state"/>), then xterm's
    /// input (a <c>focus</c> message, which the page answers with its <c>focus-state</c>). False, doing nothing, before
    /// <see cref="ReplayDone"/> or when the control cannot take it (not shown yet).</summary>
    public bool FocusTerminal(FocusState state)
    {
        if (_closed || !IsReplayDone || !_web.Focus(state))
            return false;
        Post(Message("focus"));
        return true;
    }

    /// <summary>Closes the page's WebView2 for good; a later load does nothing.</summary>
    public void Close()
    {
        _closed = true;
        SetPageFocus(false);
        UpdateLive();
        _started = Task.FromResult(false);
        _core = null;
        _web.Close();
    }

    private async Task<bool> StartAsync()
    {
        try
        {
            s_assets ??= await (s_assetsLoad ??= Task.Run(LoadAssets));
            CoreWebView2Environment environment = await SharedEnvironmentAsync();
            CoreWebView2ControllerOptions options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await _web.EnsureCoreWebView2Async(environment, options);
            if (_closed)
                return false;
            _core = _web.CoreWebView2;
            LockDown(_core);
            return true;
        }
        catch (Exception e)
        {
            // A missing runtime is an exception here too (HRESULT file not found).
            Failed?.Invoke("WebView2 did not start: " + e.GetType().Name);
            return false;
        }
    }

    private static Task<CoreWebView2Environment> SharedEnvironmentAsync()
    {
        if (s_environment is { IsFaulted: false, IsCanceled: false } running)
            return running;
        var options = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = Hosting.HostedHtmlView.DefaultBrowserArguments,
        };
        s_environment = CoreWebView2Environment.CreateWithOptionsAsync(null, UserDataFolder(), options).AsTask();
        return s_environment;
    }

    /// <summary><c>%LOCALAPPDATA%\HistqData\WebView2-Terminal</c>; <c>&lt;stateDir&gt;\WebView2-Terminal</c> under
    /// <c>-HistqStateDir</c>, as HostedHtmlView's folder.</summary>
    private static string UserDataFolder()
    {
        StatePaths paths = ((App)Application.Current).StatePaths;
        return paths.IsStateDirMode
            ? Path.Combine(paths.Root, "WebView2-Terminal")
            : Path.Combine(paths.DataRoot, "WebView2-Terminal");
    }

    private static Dictionary<string, (byte[] Body, string Headers)> LoadAssets()
    {
        var assembly = typeof(TerminalWebView).Assembly;
        var assets = new Dictionary<string, (byte[] Body, string Headers)>(StringComparer.Ordinal);
        foreach ((string path, string file, string type) in s_files)
        {
            using Stream stream = assembly.GetManifestResourceStream(ResourcePrefix + file)
                ?? throw new InvalidOperationException("Missing terminal asset " + file);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            assets[PageUrl + path] = (copy.ToArray(), "Content-Type: " + type + "; charset=utf-8\n"
                + "Content-Security-Policy: " + ContentSecurityPolicy + "\nX-Content-Type-Options: nosniff");
        }

        return assets;
    }

    private void LockDown(CoreWebView2 core)
    {
        CoreWebView2Settings settings = core.Settings;
        settings.IsScriptEnabled = true;
        settings.IsWebMessageEnabled = true;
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
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) =>
        {
            e.Cancel = true;
            e.Handled = true;
        };
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.NavigationCompleted += OnNavigationCompleted;
        core.WebMessageReceived += OnWebMessageReceived;
        core.ProcessFailed += OnProcessFailed;
    }

    /// <summary>The page's own files, GET only; an empty 403 for everything else.</summary>
    private void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        CoreWebView2WebResourceRequest request = e.Request;
        if (s_assets is { } assets && assets.TryGetValue(request.Uri, out var asset)
            && string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            e.Response = sender.Environment.CreateWebResourceResponse(
                new MemoryStream(asset.Body, writable: false).AsRandomAccessStream(), 200, "OK", asset.Headers);
            return;
        }

        NonOriginRequests++;
        e.Response = sender.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
    }

    /// <summary>Only the host's own load of <see cref="PageUrl"/> goes ahead (counted, as HostedHtmlView: WebView2
    /// reports the host's Navigate as user initiated).</summary>
    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_expectedLoads > 0 && !e.IsRedirected && string.Equals(e.Uri, PageUrl, StringComparison.Ordinal))
        {
            _expectedLoads--;
            _pageNavigationId = e.NavigationId;
            return;
        }

        e.Cancel = true;
    }

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.NavigationId != _pageNavigationId || _closed)
            return;
        if (!e.IsSuccess)
        {
            // A load replaced by a newer one of the host's own ends cancelled: the newer one carries on.
            if (_expectedLoads == 0)
            {
                _replacing = false;
                Failed?.Invoke("load failed: " + e.WebErrorStatus.ToString());
            }

            return;
        }

        // The new page sends nothing before init (every send in terminal.js waits for its terminal).
        _replacing = false;
        _initPosted = true;
        TerminalViewOptions options = _options;
        bool replay = _replay;
        Post(Message("init", w =>
        {
            WriteOptions(w, options);
            w.WriteBoolean("replay", replay);
            w.WriteNumber("buildNumber", Environment.OSVersion.Version.Build);
        }));
    }

    private void OnProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs e)
    {
        CoreWebView2ProcessFailedKind kind = e.ProcessFailedKind;
        if (kind is not (CoreWebView2ProcessFailedKind.RenderProcessExited
            or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
            or CoreWebView2ProcessFailedKind.BrowserProcessExited))
            return;
        if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            s_environment = null;
        IsReady = false;
        SetPageFocus(false);
        UpdateLive();
        Failed?.Invoke("page process ended: " + kind.ToString());
    }

    /// <summary>Live = ready, shown, loaded, not closed. Leaving it drops the queued output (the owner keeps it),
    /// starts a new ack generation and resumes a paused reader.</summary>
    private void UpdateLive()
    {
        bool live = IsReady && _shown && _inTree && !_closed;
        if (live == _live)
            return;
        lock (_gate)
        {
            _live = live;
            if (!live)
            {
                _pending.Clear();
                _headOffset = 0;
                _pendingBytes = 0;
                _postedUnacked = 0;
                _flushQueued = false;
                _generation++;
                _decoder.Reset();
                if (_paused)
                {
                    _paused = false;
                    ResumeReading?.Invoke();
                }
            }
        }

        if (!live)
        {
            _replayEndPending = false;
            UnhookRendering();
            SetPageFocus(false);
        }
    }

    private void SetPageFocus(bool has) => PageHasFocus = has;

    private void HookRendering()
    {
        if (_renderingHooked)
            return;
        _renderingHooked = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked)
            return;
        _renderingHooked = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    /// <summary>Queued output on an idle view (Rendering not hooked): one chunk posted at once, then the frame hooked,
    /// which posts the rest and marks the frame's end. A view already hooked waits for its frame. UI thread.</summary>
    private void Flush()
    {
        if (!_renderingHooked)
        {
            string? chunk;
            lock (_gate)
                chunk = TakeChunkLocked(out _);
            if (chunk is not null)
                Post(chunk);
        }

        HookRendering();
    }

    /// <summary>A frame: posts one chunk of at most 64 KB; once the queue is empty, the replay's end if asked, and
    /// unhooks.</summary>
    private void OnRendering(object? sender, object e)
    {
        bool drained;
        string? chunk;
        lock (_gate)
        {
            chunk = TakeChunkLocked(out drained);
            if (drained)
                _flushQueued = false;
        }

        if (chunk is not null)
            Post(chunk);
        if (!drained)
            return;
        UnhookRendering();
        if (_replayEndPending && _live && !_replayEndPosted)
        {
            _replayEndPending = false;
            _replayEndPosted = true;
            Post(Message("replay-end"));
        }
    }

    /// <summary>The next output message of at most 64 KB (counted as posted; null when not live or nothing waits),
    /// under the lock on the UI thread, which posts it next; <paramref name="drained"/> when nothing waits after it or
    /// the view is not live.</summary>
    private string? TakeChunkLocked(out bool drained)
    {
        drained = !_live || _pendingBytes == 0;
        if (drained)
            return null;
        int take = (int)Math.Min(MaxPostBytes, _pendingBytes);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(take);
        TakeLocked(bytes.AsSpan(0, take));
        char[] chars = ArrayPool<char>.Shared.Rent(_decoder.GetCharCount(bytes, 0, take, flush: false));
        int count = _decoder.GetChars(bytes, 0, take, chars, 0, flush: false);
        _postedUnacked += take;
        string message = OutputMessage(chars.AsSpan(0, count), take, _generation);
        ArrayPool<byte>.Shared.Return(bytes);
        ArrayPool<char>.Shared.Return(chars);
        PostedBytes += take;
        drained = _pendingBytes == 0;
        return message;
    }

    private void TakeLocked(Span<byte> target)
    {
        int filled = 0;
        while (filled < target.Length)
        {
            byte[] head = _pending.Peek();
            int n = Math.Min(head.Length - _headOffset, target.Length - filled);
            head.AsSpan(_headOffset, n).CopyTo(target[filled..]);
            filled += n;
            _headOffset += n;
            if (_headOffset == head.Length)
            {
                _pending.Dequeue();
                _headOffset = 0;
            }
        }

        _pendingBytes -= target.Length;
    }

    private void Post(string json)
    {
        if (_core is not { } core || _closed)
            return;
        try
        {
            core.PostWebMessageAsJson(json);
        }
        catch (Exception)
        {
            // The page or its process is gone: ProcessFailed or the next load says so.
        }
    }

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || _replacing)
            return;
        string? json = null;
        try
        {
            // The sender's origin and the main frame's own document (a frame never loads: FrameNavigationStarting).
            if (string.Equals(e.Source, PageUrl, StringComparison.Ordinal)
                && string.Equals(sender.Source, PageUrl, StringComparison.Ordinal))
                json = e.WebMessageAsJson;
        }
        catch (Exception)
        {
            // Unreadable message: dropped below.
        }

        if (json is null || json.Length > MaxMessageChars || !Handle(json))
        {
            DroppedMessages++;
#if HISTQ_QA
            QaCountDrop(json is null ? "source" : json.Length > MaxMessageChars ? "size" : QaDropReason(json));
#endif
        }
    }

    /// <summary>One page message through the allow-list; false when refused.</summary>
    private bool Handle(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, s_readerOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            JsonElement m = document.RootElement;
            if (m.ValueKind != JsonValueKind.Object || GetText(m, "type") is not { } type)
                return false;
            return type switch
            {
                "input" => OnInput(m),
                "resize" => OnResize(m),
                "ack" => OnAck(m),
                "ready" => OnReady(),
                "replay-done" => OnReplayDone(),
                "focus-state" => OnFocusState(m),
                "copy" => IsReady && GetText(m, "text") is { Length: <= MaxCopyChars } text && Raise(CopyRequested, text),
                "open-link" => IsReady && GetText(m, "uri") is { Length: <= MaxLinkChars } uri
                    && WebLink.WebUri(uri) is { } web && Raise(OpenLinkRequested, web),
                "shortcut" => IsReady && GetText(m, "name") is { Length: > 0 and <= 32 } name
                    && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-') && Raise(ShortcutRequested, name),
#if HISTQ_QA
                "probe" => Raise(QaProbe, json),
#endif
                _ => false,
            };
        }
    }

    private bool OnInput(JsonElement m)
    {
        if (!IsReady || GetText(m, "data") is not { } data)
            return false;
        byte[] bytes;
        if (m.TryGetProperty("binary", out JsonElement binary) && binary.ValueKind == JsonValueKind.True)
        {
            if (data.Length > MaxInputBytes || data.Any(c => c > 0xFF))
                return false;
            bytes = Encoding.Latin1.GetBytes(data);
        }
        else
        {
            if (data.Length > MaxInputBytes || Encoding.UTF8.GetByteCount(data) > MaxInputBytes)
                return false;
            bytes = Encoding.UTF8.GetBytes(data);
        }

        if (!IsReplayDone)
        {
            ReplayInputDropped++;
            return true;
        }

        if (bytes.Length > 0)
            Input?.Invoke(bytes);
        return true;
    }

    private bool OnResize(JsonElement m)
    {
        if (!_initPosted || GetInt(m, "cols") is not { } cols || GetInt(m, "rows") is not { } rows
            || cols is < 1 or > MaxGridSize || rows is < 1 or > MaxGridSize)
            return false;
        if (cols == Columns && rows == Rows)
            return true;
        Columns = (short)cols;
        Rows = (short)rows;
        Resized?.Invoke(Columns, Rows);
        return true;
    }

    private bool OnAck(JsonElement m)
    {
        if (GetInt(m, "n") is not { } n || n < 0 || GetInt(m, "g") is not { } generation)
            return false;
        lock (_gate)
        {
            if (generation != _generation)
                return true;
            _postedUnacked -= Math.Min(n, _postedUnacked);
            if (_paused && _pendingBytes + _postedUnacked < LowWater)
            {
                _paused = false;
                ResumeReading?.Invoke();
            }
        }

        return true;
    }

    private bool OnReady()
    {
        if (!_initPosted || IsReady)
            return false;
        IsReady = true;
        UpdateLive();
        Ready?.Invoke();
        return true;
    }

    private bool OnReplayDone()
    {
        if (!IsReady || IsReplayDone)
            return false;
        IsReplayDone = true;
        ReplayDone?.Invoke();
        return true;
    }

    /// <summary>A <c>focus-state</c>: <c>has</c> a boolean. Taken while live only (a page being replaced or hidden
    /// may still report), never refused for that.</summary>
    private bool OnFocusState(JsonElement m)
    {
        if (!m.TryGetProperty("has", out JsonElement has)
            || has.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        if (IsReady && _live)
            SetPageFocus(has.ValueKind == JsonValueKind.True);
        return true;
    }

    private static bool Raise<T>(Action<T>? handler, T value)
    {
        handler?.Invoke(value);
        return true;
    }

    private static string? GetText(JsonElement m, string name) =>
        m.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? GetInt(JsonElement m, string name) =>
        m.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int number)
            ? number
            : null;

    /// <summary>The options object: every option, or with <paramref name="before"/> only those that differ from
    /// it.</summary>
    private static void WriteOptions(Utf8JsonWriter w, TerminalViewOptions o, TerminalViewOptions? before = null)
    {
        w.WriteStartObject("options");
        if (!string.Equals(o.FontFamily, before?.FontFamily, StringComparison.Ordinal))
            w.WriteString("fontFamily", o.FontFamily);
        if (o.FontSize != before?.FontSize)
            w.WriteNumber("fontSize", o.FontSize);
        if (!string.Equals(o.CursorStyle, before?.CursorStyle, StringComparison.Ordinal))
            w.WriteString("cursorStyle", o.CursorStyle);
        if (o.Scrollback != before?.Scrollback)
            w.WriteNumber("scrollback", o.Scrollback);
        if (o.BoldText != before?.BoldText)
            w.WriteBoolean("boldText", o.BoldText);
        w.WriteEndObject();
    }

    private static string Message(string type, Action<Utf8JsonWriter>? body = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            w.WriteStartObject();
            w.WriteString("type", type);
            body?.Invoke(w);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>An output chunk as data: the text a JSON string (control characters escaped), never script.</summary>
    private static string OutputMessage(ReadOnlySpan<char> text, int bytes, int generation)
    {
        var buffer = new ArrayBufferWriter<byte>(text.Length + 64);
        using (var w = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            w.WriteStartObject();
            w.WriteString("type", "output");
            w.WriteString("data", text);
            w.WriteNumber("n", bytes);
            w.WriteNumber("g", generation);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

#if HISTQ_QA
    /// <summary>QA: a <c>probe</c> message's JSON (QA builds only; a release build drops it).</summary>
    public event Action<string>? QaProbe;

    /// <summary>QA: runs a DevTools protocol method on the page (DevTools UI stays off); null before the page's
    /// WebView2 started or after <see cref="Close"/>.</summary>
    internal async Task<string?> QaCallDevToolsProtocolAsync(string method, string parametersJson) =>
        _core is { } core ? await core.CallDevToolsProtocolMethodAsync(method, parametersJson) : null;

    /// <summary>At most this many distinct reasons; any further one counts under <c>other</c>.</summary>
    private const int QaMaxDropReasons = 32;

    private readonly Dictionary<string, int> _qaDroppedReasons = new(StringComparer.Ordinal);

    /// <summary>QA: <see cref="DroppedMessages"/> by reason (their counts add up to it): <c>source</c> (another origin
    /// or unreadable), <c>size</c>, <c>parse</c> (not JSON, not an object, no type), <c>&lt;type&gt;:&lt;why&gt;</c>
    /// (<c>input:before-ready</c>, <c>resize:before-init</c>, <c>ready:already-ready</c>,
    /// <c>replay-done:already-done</c>, <c>replay-done:not-ready</c>, <c>…:malformed</c>, …) and
    /// <c>unknown:&lt;type&gt;</c> (its first 16 characters, ASCII letters, digits and <c>-</c>).</summary>
    internal IReadOnlyDictionary<string, int> QaDroppedReasons => _qaDroppedReasons;

    private void QaCountDrop(string reason)
    {
        if (!_qaDroppedReasons.ContainsKey(reason) && _qaDroppedReasons.Count >= QaMaxDropReasons)
            reason = "other";
        _qaDroppedReasons[reason] = _qaDroppedReasons.GetValueOrDefault(reason) + 1;
    }

    /// <summary>Why <see cref="Handle"/> refused <paramref name="json"/>, read right after it did (a refusing handler
    /// changes no state, so the conditions are those it saw), in the handlers' own order.</summary>
    private string QaDropReason(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, s_readerOptions);
            JsonElement m = document.RootElement;
            if (m.ValueKind != JsonValueKind.Object || GetText(m, "type") is not { } type)
                return "parse";
            return type switch
            {
                "input" => IsReady ? "input:malformed" : "input:before-ready",
                "resize" => _initPosted ? "resize:malformed" : "resize:before-init",
                "ack" => "ack:malformed",
                "ready" => !_initPosted ? "ready:before-init" : IsReady ? "ready:already-ready" : "ready:refused",
                "replay-done" => !IsReady ? "replay-done:not-ready"
                    : IsReplayDone ? "replay-done:already-done" : "replay-done:refused",
                "focus-state" => "focus-state:malformed",
                "copy" or "open-link" or "shortcut" => type + (IsReady ? ":malformed" : ":before-ready"),
                "probe" => "probe:refused",
                _ => "unknown:" + new string(
                    [.. type.Take(16).Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_')]),
            };
        }
        catch (JsonException)
        {
            return "parse";
        }
    }
#endif
}
