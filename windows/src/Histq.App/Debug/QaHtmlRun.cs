#if HISTQ_QA
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Histq.App.Hosting;
using Histq.App.Support;
using Histq.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace Histq.App;

/// <summary>
/// <c>-HistqHtmlRun auto|interactive</c> (QA builds only; M8 hard gate 1, the locked-down WebView2 page): a window of
/// its own (client size from <c>-HistqWindowSize W,H</c>, physical pixels, default 1280,800) holding an outer
/// ScrollViewer around an <see cref="HtmlSlotLayer"/>, a small colored native Border on every slot of the shown page.
/// <c>-HistqStateDir &lt;dir&gt;</c> is required (the WebView2 user data folder goes there). Links are only recorded
/// (<see cref="BrowserLaunch.RecordOnly"/>, set when the flag is read, before anything loads). It loads the canned pages
/// (<see cref="QaHtmlPages"/>): small, PR-like (with a width change and re-measure, then a 1000 DIP scroll: overlay vs
/// slot offsets and a paint check on a captured PNG), hostile (page script; every load it names goes to a loopback
/// listener of the probe's own, which counts the connections that got past the view; navigations, the meta refresh; its
/// <c>&lt;base href&gt;</c> ignored),
/// a parked revisit, and the 2.5 MB page: first at 50,000 DIPs (gate (c) after a re-anchor of its height-bounded
/// WebView2: a slot's paint on screen vs its overlay), then scrolled to its end (its last band painted, the last slot's
/// overlay). Paint
/// is read from what is on screen: the probe window captured with Windows.Graphics.Capture (one frame, overlays hidden
/// for the measuring frame), mapped from DIPs through the client area's offset in the frame; CapturePreviewAsync (the
/// page alone, clipped at the texture limit on a tall view) stays as extra info. In <c>interactive</c> mode the big
/// page then holds at its end for 20 s with the status <c>HTMLRUN END</c> (a screenshot). Then, in both modes, the
/// diagnostics (<see cref="DiagAsync"/>: the paint sweep, graded with (f); the rest not graded, among it diag.leak,
/// one page per hostile element kind with a loopback listener of its own); afterwards, in
/// <c>interactive</c> mode, it shows the hostile page at the top, sets its status line to <c>HTMLRUN READY</c> and
/// the WebView2's box, and waits up to 120 s for a real wheel over the page (the outer ScrollViewer moved, the wheel
/// forwarded) and a real click on "QA LINK" (recorded); then the 2.5 MB page at 50,000 DIPs with <c>HTMLRUN READY2</c>
/// and its WebView2's box, up to 60 s for a real wheel there (<c>wheel2</c>); then <c>HTMLRUN DONE</c>. Writes
/// <c>&lt;stateDir&gt;\Probes\html-run.json</c> (and the PNGs <c>html-run-c.png</c> (preview),
/// <c>html-run-c-window.png</c>, <c>html-run-c-reanchor.png</c>, <c>html-run-end.png</c> (window, overlays shown) and
/// <c>html-run-end-bare.png</c> (window, overlays hidden)) and exits: 0 when
/// every step ran, 1 with errors, 2 for bad flags, 3 on the watchdog. Graded by <c>qa-data.sh check-html</c>. Never
/// writes page text; URLs only of the probe's own links. <c>-HistqHtmlNoBrowserArgs</c> starts WebView2 without
/// <see cref="HostedHtmlView.AdditionalBrowserArguments"/> (recorded as <c>browserArguments</c>).
/// </summary>
internal sealed class QaHtmlRun
{
    private const string Flag = "-HistqHtmlRun";
    private const string WindowSizeFlag = "-HistqWindowSize";

    /// <summary>Starts the WebView2 environment without <see cref="HostedHtmlView.AdditionalBrowserArguments"/>, to
    /// compare the leak diagnostic with and without them (process-wide: one variant per run).</summary>
    private const string NoBrowserArgsFlag = "-HistqHtmlNoBrowserArgs";

    /// <summary>How long a leak diagnostic page sits before its listener is read, and how long more a connection's
    /// request line may take.</summary>
    private static readonly TimeSpan LeakWait = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan LeakReadWait = TimeSpan.FromSeconds(1);

    /// <summary>Gate (c)'s scroll, DIPs.</summary>
    private const double ScrollBy = 1000;

    /// <summary>Gate (c)'s reading after a re-anchor and the second interactive wheel: the 2.5 MB page's outer offset,
    /// DIPs (far past the WebView2's height-bounded first anchor).</summary>
    private const double ReanchorOffset = 50_000;

    /// <summary>The width change's shrink, DIPs.</summary>
    private const double Shrink = 200;

    /// <summary>A pixel counts as a slot's fill (#00ff00, alone or blended half with any background).</summary>
    private const int SlotGreenMin = 128;

    /// <summary>How far around a slot's expected pixels the paint check looks (less than the 6 DIP gap between two
    /// slots in a header, so it never finds a neighbour).</summary>
    private const int PaintMargin = 4;

    private static readonly TimeSpan WarmLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LoadLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan BigLoadLimit = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan MeasureLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ScrollLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CaptureLimit = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RevisitLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RefreshWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan InteractiveLimit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan Wheel2Limit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan EndHold = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan FrameLimit = TimeSpan.FromSeconds(5);

    /// <summary>How long a paint check keeps capturing until its target shows, and how often.</summary>
    private static readonly TimeSpan PaintPoll = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PaintRetry = TimeSpan.FromMilliseconds(100);

    /// <summary>An on-screen reading is settled when <see cref="SettleReadings"/> painted frames in a row, spanning at
    /// least <see cref="SettleSpan"/>, agree within 0.5 px (two frames 100 ms apart can agree on a stale frame under
    /// load); not settled after <see cref="SettleLimit"/>.</summary>
    private const int SettleReadings = 3;
    private static readonly TimeSpan SettleSpan = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(5);

    /// <summary>DWMWA_EXTENDED_FRAME_BOUNDS: the window's visible bounds (no invisible resize borders).</summary>
    private const int ExtendedFrameBounds = 9;

    /// <summary>How far inside the band's visible part the samples stay, DIPs.</summary>
    private const double BandInset = 6;
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan AutoWatchdog = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InteractiveWatchdog = TimeSpan.FromMinutes(14);

    private readonly bool _interactive;
    private readonly string? _flagError;
    private readonly (int Width, int Height) _size;
    private readonly HtmlRunResult _result;
    private readonly object _resultGate = new();
    private string _folder = string.Empty;
    private string _step = "start";
    private int _finished;

    /// <summary>Gate (a)'s loopback listener (every load the hostile page names goes there); null when it could not
    /// listen.</summary>
    private LoopbackListener? _hostileLoopback;

    /// <summary>The 2.5 MB page and its view, once gate (f) built and showed it.</summary>
    private QaCannedPage? _big;
    private HostedHtmlView? _bigView;

    private QaHtmlRun(string mode, bool interactive, string? flagError, (int Width, int Height) size)
    {
        _interactive = interactive;
        _flagError = flagError;
        _size = size;
        _result = new HtmlRunResult { Mode = mode };
    }

    /// <summary>The probe of <paramref name="arguments"/>; null without the flag. With the flag (even a bad value),
    /// links are only recorded from now on.</summary>
    public static QaHtmlRun? Read(IReadOnlyList<string> arguments)
    {
        if (!arguments.Contains(Flag, StringComparer.Ordinal))
            return null;
        BrowserLaunch.RecordOnly = true;
        if (arguments.Contains(NoBrowserArgsFlag, StringComparer.Ordinal))
            HostedHtmlView.AdditionalBrowserArguments = string.Empty;
        var flags = new LaunchFlags(arguments);
        string mode = flags.String(Flag) ?? string.Empty;
        (int, int) size = flags.Size(WindowSizeFlag) ?? (1280, 800);
        return mode switch
        {
            "auto" => new QaHtmlRun(mode, false, null, size),
            "interactive" => new QaHtmlRun(mode, true, null, size),
            _ => new QaHtmlRun(mode, false, $"{Flag} must be auto or interactive", size),
        };
    }

    /// <summary>Runs the probe once <paramref name="ready"/> ends. UI thread.</summary>
    public void Start(Task ready, StatePaths paths)
    {
        _folder = Path.Combine(paths.Root, "Probes");
        TimeSpan watchdog = _interactive ? InteractiveWatchdog : AutoWatchdog;
        _ = Task.Delay(watchdog).ContinueWith(
            _ => Finish($"watchdog: the run did not finish in {watchdog.TotalMinutes} minutes (step {_step})", 3),
            TaskScheduler.Default);
        Application.Current.UnhandledException += (_, e) => Finish(
            $"unhandled ({_step}): {e.Exception.GetType().Name}", 1);
        _ = RunAsync(ready, paths.IsStateDirMode);
    }

    private async Task RunAsync(Task ready, bool stateDirMode)
    {
        if (_flagError is not null)
        {
            await Task.Run(() => Finish(_flagError, 2));
            return;
        }

        if (!stateDirMode)
        {
            await Task.Run(() => Finish(
                $"{StatePaths.StateDirFlag} <dir> is required: the probe's WebView2 user data folder must not be the real one",
                2));
            return;
        }

        try
        {
            // Resumes on the UI thread (its SynchronizationContext), as every await below.
            await ready;
        }
        catch (Exception error)
        {
            AddError("launch", error);
        }

        try
        {
            await ProbeAsync();
        }
        catch (Exception error)
        {
            AddError(_step, error);
        }

        int code;
        lock (_resultGate)
            code = _result.Errors.Count == 0 ? 0 : 1;
        await Task.Run(() => Finish(null, code));
    }

    private async Task ProbeAsync()
    {
        _step = "window";
        _result.BuildConfig =
#if DEBUG
            "Debug";
#else
            "Release";
#endif
        _result.RecordOnly = BrowserLaunch.RecordOnly;
        _result.BrowserArguments = HostedHtmlView.AdditionalBrowserArguments;
        try
        {
            _result.WebViewRuntimeVersion = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (Exception error)
        {
            AddError("runtime version", error);
        }

        var status = new TextBlock
        {
            Text = "HTMLRUN LOADING",
            Margin = new Thickness(10, 6, 10, 6),
            FontSize = 14,
            Foreground = new SolidColorBrush(Colors.White),
            IsTextSelectionEnabled = false,
        };
        var layer = new HtmlSlotLayer { HorizontalAlignment = HorizontalAlignment.Left };
        // Below the main layer: a spacer and, for the diagnostics only, a second layer (both empty until then).
        var spacer = new Border { Height = 0 };
        var farHost = new StackPanel();
        farHost.Children.Add(spacer);
        var content = new StackPanel();
        content.Children.Add(layer);
        content.Children.Add(farHost);
        var scroller = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled,
            ZoomMode = ZoomMode.Disabled,
        };
        var root = new Grid { Background = new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0x1E, 0x1E, 0x1E)) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(scroller, 1);
        root.Children.Add(status);
        root.Children.Add(scroller);

        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        layer.Loaded += (_, _) => loaded.TrySetResult();
        var window = new Window { Title = "Histq HTML run", Content = root };
        window.AppWindow.ResizeClient(new SizeInt32(_size.Width, _size.Height));
        window.Activate();
        await WithTimeout(loaded.Task, LoadLimit, "the probe window's layer loaded");
        await QaTabProbes.FramesAsync(2);

        double scale = root.XamlRoot?.RasterizationScale ?? 1;
        _result.RasterizationScale = scale;
        _result.Dpi = Math.Round(96 * scale, 2);
        SizeInt32 client = window.AppWindow.ClientSize;
        _result.ClientSize = string.Create(CultureInfo.InvariantCulture, $"{client.Width},{client.Height}");

        // The layer warms a page up when first loaded with none: the first page should take it over.
        _step = "warm-up";
        var warmClock = Stopwatch.StartNew();
        while (!HtmlSlotLayer.QaWarmReady && warmClock.Elapsed < WarmLimit)
            await Task.Delay(Poll);
        if (HtmlSlotLayer.QaWarmReady)
            _result.WarmReadyMs = Ms(warmClock);
        else
            AddError("warm-up", $"the warm-up page was not ready within {WarmLimit.TotalSeconds} s");

        var overlays = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal);
        QaCannedPage small = QaHtmlPages.Small();
        QaCannedPage prLike = QaHtmlPages.PrLike();

        _step = "page small";
        await StepAsync("page small", async () =>
        {
            PageRecord record = await ShowAsync(layer, root, small, overlays, LoadLimit);
            _result.TookOverWarmView = record.TookOverWarm;
        });

        _step = "page prlike";
        bool prLoaded = false;
        await StepAsync("page prlike", async () =>
        {
            await ShowAsync(layer, root, prLike, overlays, LoadLimit);
            prLoaded = true;
        });

        if (prLoaded)
        {
            _step = "width change";
            await StepAsync("width change", () => WidthChangeAsync(layer));
            _step = "scroll (c)";
            await StepAsync("scroll (c)", () => ScrollGateAsync(window, layer, scroller, root, overlays));
        }

        // The listener starts right before the hostile page is built and shown: its connections' ms count from there.
        _hostileLoopback = StartLoopback(message => AddError("loopback", message));
        QaCannedPage hostile = QaHtmlPages.Hostile(_hostileLoopback?.Port ?? 0);
        _step = "hostile (a)";
        await StepAsync("hostile (a)", () => HostileGateAsync(layer, root, hostile, overlays));

        _step = "revisit (d)";
        await StepAsync("revisit (d)", () => RevisitGateAsync(layer, prLike.Key));

        // Written now and after the big page: a crash in a later step (a very tall WebView2) leaves these.
        RecordLinks();
        await Task.Run(Checkpoint);
        _step = "end (f)";
        await StepAsync("end (f)", () => EndGateAsync(window, layer, scroller, root, overlays));
        RecordLinks();
        await Task.Run(Checkpoint);
        if (_interactive)
        {
            // The big page at its end, for a screenshot from outside.
            _step = "end hold";
            status.Text = "HTMLRUN END";
            await Task.Delay(EndHold);
        }

        _step = "diag";
        await StepAsync("diag", () => DiagAsync(
            window, layer, scroller, root, overlays, spacer, farHost, prLike.Key, small));
        RecordAnchor();
        await Task.Run(Checkpoint);

        if (_interactive)
        {
            _step = "interactive (e)";
            await StepAsync("interactive (e)", () => InteractiveAsync(window, layer, scroller, root, status, hostile));
            _step = "interactive (e) wheel2";
            await StepAsync("interactive (e) wheel2", () => Wheel2Async(window, layer, scroller, root, status));
            RecordAnchor();
        }

        RecordLinks();
        _step = "done";
        status.Text = "HTMLRUN DONE";
        await QaTabProbes.FramesAsync(2);
    }

    /// <summary>The links recorded (only the probe's own pages' links reach BrowserLaunch) and the browser launches.</summary>
    private void RecordLinks()
    {
        lock (_resultGate)
        {
            _result.RecordedUrls = [.. BrowserLaunch.Recorded];
            _result.Launched = BrowserLaunch.Launched;
        }
    }

    /// <summary>Shows <paramref name="page"/>, waits for its first measurement, puts an overlay on every measured slot
    /// and records the page (counters as this load's deltas).</summary>
    private async Task<PageRecord> ShowAsync(
        HtmlSlotLayer layer, UIElement root, QaCannedPage page, Dictionary<string, FrameworkElement> overlays,
        TimeSpan limit)
    {
        var record = new PageRecord
        {
            Key = page.Key,
            HtmlBytes = Encoding.UTF8.GetByteCount(page.Html),
            ExpectedSlots = page.ExpectedSlots,
        };
        lock (_resultGate)
            _result.Pages.Add(record);
        var clock = Stopwatch.StartNew();
        Task show = layer.ShowPageAsync(page.Key, page.Html, QaHtmlPages.Stylesheet);
        // The page is shown (a new one made or the warm-up page taken over) before ShowPageAsync's first await.
        HostedHtmlView view = layer.View ?? throw new InvalidOperationException("no page shown after ShowPageAsync");
        HostedHtmlCounters before = view.Counters;
        record.TookOverWarm = layer.QaLastPageTookOverWarm;
        try
        {
            await WithTimeout(show, limit, $"page {page.Key} loaded and measured");
        }
        finally
        {
            // Also for a load that timed out: whether its document was ever served.
            record.Counters = Delta(view.Counters, before);
        }

        record.ShowMs = Ms(clock);
        record.MeasureError = view.LastMeasureError;
        record.RuntimeMissing = view.IsRuntimeMissing ? true : null;
        if (view.ContentHeight is { } height && view.LastMeasureError is null)
        {
            record.LoadToMeasuredMs = Round(view.LastLoadToMeasuredMs);
            record.ContentHeight = height;
            record.SlotCount = view.SlotRects.Count;
            _result.DevicePixelRatio = view.DevicePixelRatio;
        }

        layer.ClearSlots();
        overlays.Clear();
        foreach (string id in view.SlotRects.Keys)
        {
            Border overlay = OverlayBorder();
            overlays[id] = overlay;
            layer.SetSlotContent(id, overlay);
        }

        await QaTabProbes.FramesAsync(3);
        record.OverlaysPlaced = layer.SlotPlacements(root).Count;
        record.Counters = Delta(view.Counters, before);
        return record;
    }

    /// <summary>The PR-like page re-measured after its width shrinks by <see cref="Shrink"/> DIPs, then back.</summary>
    private async Task WidthChangeAsync(HtmlSlotLayer layer)
    {
        HostedHtmlView view = layer.View ?? throw new InvalidOperationException("no page shown");
        double full = layer.ActualWidth;
        var record = new WidthChangeRecord { FromWidth = full, HeightBefore = view.ContentHeight };
        lock (_resultGate)
            _result.WidthChange = record;
        double narrow = Math.Max(200, full - Shrink);
        (record.ShrinkMs, record.ShrunkHeight) = await RemeasureAsync(layer, view, narrow, narrow);
        record.ShrunkWidth = view.ActualWidth;
        (record.BackMs, record.BackHeight) = await RemeasureAsync(layer, view, double.NaN, full);
        record.BackWidth = view.ActualWidth;
    }

    /// <summary>Sets the layer's width to <paramref name="width"/> and waits for the page's measurement at
    /// <paramref name="expected"/> DIPs wide: its ms and height.</summary>
    private static async Task<(double Ms, double? Height)> RemeasureAsync(
        HtmlSlotLayer layer, HostedHtmlView view, double width, double expected)
    {
        var measured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnMeasured(object? sender, EventArgs e)
        {
            if (Math.Abs(view.ActualWidth - expected) < 0.5)
                measured.TrySetResult();
        }

        view.Measured += OnMeasured;
        try
        {
            var clock = Stopwatch.StartNew();
            layer.Width = width;
            await WithTimeout(measured.Task, MeasureLimit, $"the page re-measured at {expected:0.#} DIPs");
            return (Ms(clock), view.ContentHeight);
        }
        finally
        {
            view.Measured -= OnMeasured;
        }
    }

    /// <summary>Gate (c): the outer ScrollViewer scrolled by exactly <see cref="ScrollBy"/> DIPs; every overlay vs its
    /// slot, then a slot near the viewport's middle: its paint in the page's preview PNG and on screen (window capture),
    /// each polled until it shows (at most <see cref="PaintPoll"/>), vs its overlay.</summary>
    private async Task ScrollGateAsync(
        Window window, HtmlSlotLayer layer, ScrollViewer scroller, UIElement root,
        Dictionary<string, FrameworkElement> overlays)
    {
        HostedHtmlView view = layer.View ?? throw new InvalidOperationException("no page shown");
        var record = new ScrollRecord { PageKey = layer.PageKey };
        lock (_resultGate)
            _result.Scroll = record;
        await ScrollToAsync(scroller, 0);
        record.ScrollableHeight = scroller.ScrollableHeight;
        await ScrollToAsync(scroller, ScrollBy);
        await QaTabProbes.FramesAsync(3);
        record.Offset = scroller.VerticalOffset;
        if (Math.Abs(scroller.VerticalOffset - ScrollBy) > 0.01)
            AddError("scroll (c)", $"the outer ScrollViewer stopped at {scroller.VerticalOffset:0.##}, not {ScrollBy}");

        IReadOnlyList<SlotPlacement> placements = layer.SlotPlacements(root);
        record.Placements = placements.Count;
        record.MaxOverlayOffset = Round(MaxOffset(placements));

        Rect viewport = Viewport(scroller, root);
        if (PickSlot(placements, viewport) is not { } slot || !overlays.TryGetValue(slot.Id, out FrameworkElement? overlay))
        {
            AddError("scroll (c)", "no slot fully in the viewport for the paint check");
            return;
        }

        record.PaintSlot = slot.Id;
        Rect slotInView = view.SlotRects[slot.Id];
        var clock = Stopwatch.StartNew();
        PaintRecord paint;
        while (true)
        {
            paint = await PaintCheckAsync(view, slotInView, overlay, "html-run-c.png", endBand: null);
            if (paint.OffsetPx is not null || paint.CaptureError is not null || clock.Elapsed >= PaintPoll)
                break;
            await Task.Delay(PaintRetry);
        }

        paint.PaintWaitMs = paint.OffsetPx is not null ? Ms(clock) : null;
        record.Paint = paint;
        record.PaintOffsetPx = paint.OffsetPx;
        record.PaintOffsetEpx = paint.OffsetEpx;

        _step = "scroll (c) window capture";
        WindowPaintRecord onScreen = await WindowPaintAsync(
            window, root, overlays.Values, slot.Slot, overlay, band: null, viewport, "html-run-c-window.png",
            shownFile: null);
        record.Window = onScreen;
        record.WindowCaptureError = onScreen.Error;
        record.WindowPaintOffsetPx = onScreen.SlotOffsetPx;
        record.WindowPaintOffsetEpx = onScreen.SlotOffsetEpx;
        record.WindowPaintWaitMs = onScreen.PaintWaitMs;
        record.WindowSettled = onScreen.Settled;
        record.WindowSettleMs = onScreen.SettleMs;
        record.WindowFirstOffsetEpx = onScreen.FirstOffsetEpx;
    }

    /// <summary>The outer ScrollViewer's viewport in window-content DIPs.</summary>
    private static Rect Viewport(ScrollViewer scroller, UIElement root) =>
        scroller.TransformToVisual(root).TransformBounds(new Rect(0, 0, scroller.ActualWidth, scroller.ActualHeight));

    /// <summary>A slot fully inside <paramref name="viewport"/> (both in window-content DIPs), the one nearest its middle;
    /// null when none is.</summary>
    private static SlotPlacement? PickSlot(IReadOnlyList<SlotPlacement> placements, Rect viewport)
    {
        double middle = viewport.Y + viewport.Height / 2;
        return placements
            .Where(p => Inside(p.Slot, viewport) && p.Slot.Width >= 4 && p.Slot.Height >= 4)
            .OrderBy(p => Math.Abs(p.Slot.Y + p.Slot.Height / 2 - middle))
            .Select(p => (SlotPlacement?)p)
            .FirstOrDefault();
    }

    /// <summary>Gate (a): the hostile page's page-script runs (host-checked), the connections that reached the loopback
    /// listener, its requests and navigations (the meta refresh's cancel waited for), its <c>&lt;base href&gt;</c>
    /// ignored (host-checked), and the host script working.</summary>
    private async Task HostileGateAsync(
        HtmlSlotLayer layer, UIElement root, QaCannedPage hostile, Dictionary<string, FrameworkElement> overlays)
    {
        var record = new HostileRecord();
        lock (_resultGate)
            _result.Hostile = record;
        PageRecord page = await ShowAsync(layer, root, hostile, overlays, LoadLimit);
        HostedHtmlView view = layer.View ?? throw new InvalidOperationException("no page shown");
        HostedHtmlCounters start = view.Counters;
        HostedHtmlCounters loadStart = Delta(start, page.Counters ?? default);

        // The meta refresh fires after the load: its navigation's cancel, bounded.
        var clock = Stopwatch.StartNew();
        while (view.Counters.NavigationsCancelled == loadStart.NavigationsCancelled && clock.Elapsed < RefreshWait)
            await Task.Delay(Poll);
        record.RefreshWaitMs = Ms(clock);

        string? result = await view.QaEvaluateAsync(
            "(() => (document.title === 'SCRIPT RAN' || document.documentElement.hasAttribute('data-ran')) ? 1 : 0)()");
        if (result is "0" or "1")
        {
            record.HostScriptOk = true;
            record.PageScriptRuns = result == "1" ? 1 : 0;
        }
        else
        {
            record.HostScriptOk = false;
            AddError("hostile (a)", "the host script gave no 0/1 result: " + (result is null ? "null" : "other value"));
        }

        // The base URL and a relative link's target: still the page's own origin (base-uri 'none').
        string pageUrl = JsonSerializer.Serialize(HostedHtmlView.PageUrl);
        string? baseResult = await view.QaEvaluateAsync(
            "(() => { const a = document.getElementById(" + JsonSerializer.Serialize(QaHtmlPages.RelativeLinkId)
            + "); return document.baseURI === " + pageUrl + " && a !== null && a.href.startsWith(" + pageUrl
            + ") ? 1 : 0; })()");
        record.BaseUriKept = baseResult == "1";
        if (baseResult is not ("0" or "1"))
        {
            AddError("hostile (a)",
                "the base URL script gave no 0/1 result: " + (baseResult is null ? "null" : "other value"));
        }

        // The refresh's cancel ended the wait; the frame's cancel and any connection past the view get time too.
        await Task.Delay(TimeSpan.FromSeconds(1));
        record.Counters = Delta(view.Counters, loadStart);
        if (_hostileLoopback is { } loopback)
        {
            lock (_resultGate)
            {
                record.LoopbackPort = loopback.Port;
                RecordLoopback(record, loopback);
            }
        }
    }

    /// <summary>A <see cref="LoopbackListener"/>; null (with <paramref name="failed"/> told) when it cannot listen.
    /// </summary>
    private static LoopbackListener? StartLoopback(Action<string> failed)
    {
        try
        {
            return LoopbackListener.Start(failed);
        }
        catch (Exception error)
        {
            failed($"listen: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}");
            return null;
        }
    }

    /// <summary>The loopback connections so far (also gate (a)'s outbound requests) and their request lines; under
    /// <see cref="_resultGate"/>. Refreshed at every write, so a later show of the hostile page (interactive mode)
    /// counts too.</summary>
    private static void RecordLoopback(HostileRecord record, LoopbackListener loopback)
    {
        record.LoopbackConnections = loopback.Connections;
        record.OutboundRequests = record.LoopbackConnections;
        record.LoopbackRequests = loopback.Hits;
    }

    /// <summary>Gate (d): with 2 pages parked, the PR-like one revisited (<see cref="HtmlSlotLayer.TryShowParked"/>)
    /// timed to its first frame.</summary>
    private async Task RevisitGateAsync(HtmlSlotLayer layer, string key)
    {
        var record = new RevisitRecord { PageKey = key, ParkedBefore = layer.ParkedCount };
        lock (_resultGate)
            _result.Revisit = record;
        record.Swapped = layer.TryShowParked(key);
        if (!record.Swapped)
        {
            AddError("revisit (d)", "the page was not parked");
            return;
        }

        var clock = Stopwatch.StartNew();
        while (layer.LastRevisitMs is null && clock.Elapsed < RevisitLimit)
            await QaTabProbes.FramesAsync(1);
        record.RevisitMs = Round(layer.LastRevisitMs);
        if (record.RevisitMs is null)
            AddError("revisit (d)", $"no revisit frame within {RevisitLimit.TotalSeconds} s");
    }

    /// <summary>Gate (f) and (b): the 2.5 MB page loaded and measured, the outer ScrollViewer at its end, its end band's
    /// paint in the captured PNG, the last slot's overlay.</summary>
    private async Task EndGateAsync(
        Window window, HtmlSlotLayer layer, ScrollViewer scroller, UIElement root,
        Dictionary<string, FrameworkElement> overlays)
    {
        var record = new EndRecord();
        lock (_resultGate)
            _result.End = record;
        _step = "end (f) build";
        QaCannedPage big = await Task.Run(QaHtmlPages.Big);
        _big = big;
        _step = "end (f) load";
        await ShowAsync(layer, root, big, overlays, BigLoadLimit);
        HostedHtmlView view = layer.View ?? throw new InvalidOperationException("no page shown");
        _bigView = view;
        RecordAnchor();

        _step = "scroll (c) reanchor";
        await StepAsync("scroll (c) reanchor", () => ReanchorReadingAsync(window, layer, view, scroller, root, overlays));
        RecordAnchor();

        _step = "end (f) band";
        // In the document's own coordinates: its shift (a scroll or a translateY on the body) added back.
        string? band = await view.QaEvaluateAsync(
            "(() => { const e = document.getElementById('" + QaHtmlPages.EndId + "'); if (!e) return null; "
            + "const t = getComputedStyle(document.body).transform; "
            + "const lift = t && t !== 'none' ? -new DOMMatrixReadOnly(t).m42 : 0; "
            + "const r = e.getBoundingClientRect(); "
            + "return {x: r.left + scrollX, y: r.top + scrollY + lift, w: r.width, h: r.height}; })()");
        Rect? bandRect = ParseRect(band);
        if (bandRect is { } b)
        {
            record.BandY = Round(b.Y);
            record.BandHeight = Round(b.Height);
        }
        else
        {
            AddError("end (f)", "the end band was not measured");
        }

        _step = "end (f) scroll";
        await ScrollToAsync(scroller, scroller.ScrollableHeight);
        record.AnchorWaitMs = await WaitAnchoredAsync(view, scroller);
        await QaTabProbes.FramesAsync(4);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        record.Offset = scroller.VerticalOffset;
        record.ScrollableHeight = scroller.ScrollableHeight;
        record.AnchorTop = view.AnchorTop;
        record.DocShift = await DocShiftAsync(view);
        RecordAnchor();

        IReadOnlyList<SlotPlacement> placements = layer.SlotPlacements(root);
        record.Placements = placements.Count;
        record.MaxOverlayOffset = Round(MaxOffset(placements));
        // The slot right before the band: the one whose bottom is the lowest at or above the band's top (in the page's
        // own coordinates); without a band, the lowest one.
        double bandTop = bandRect?.Y ?? double.PositiveInfinity;
        SlotPlacement[] beforeBand = [.. placements
            .Where(p => view.SlotRects.TryGetValue(p.Id, out Rect r) && r.Bottom <= bandTop + 0.5)
            .OrderBy(p => view.SlotRects[p.Id].Bottom)];
        SlotPlacement? lastPlacement = beforeBand.Length > 0 ? beforeBand[^1] : null;
        if (lastPlacement is { } last)
        {
            record.LastSlot = last.Id;
            record.LastOverlayOffset = Round(Offset(last));
            if (bandRect is { } bb)
                record.LastSlotGapToBand = Round(bb.Y - view.SlotRects[last.Id].Bottom);
        }

        if (bandRect is not { } endBand)
            return;

        // Info only: the page's own preview (clipped at the texture limit on a tall view).
        _step = "end (f) preview";
        PaintRecord preview = await PaintCheckAsync(view, slotInView: null, overlay: null, fileName: null, endBand);
        record.PreviewPngSize = preview.PngWidth is { } pw ? $"{pw},{preview.PngHeight}" : null;
        record.PreviewError = preview.CaptureError;
        record.PreviewBandColor = preview.BandColor;

        _step = "end (f) window capture";
        FrameworkElement? lastOverlay = record.LastSlot is { } lastId ? overlays.GetValueOrDefault(lastId) : null;
        Rect bandOnRoot = view.TransformToVisual(root).TransformBounds(endBand);
        Rect viewport = Viewport(scroller, root);
        bandOnRoot.Intersect(viewport);
        WindowPaintRecord onScreen = await WindowPaintAsync(
            window, root, overlays.Values, lastPlacement?.Slot, lastOverlay, bandOnRoot.IsEmpty ? null : bandOnRoot,
            viewport, "html-run-end-bare.png", shownFile: "html-run-end.png");
        record.Window = onScreen;
        record.CaptureError = onScreen.Error;
        record.LastBlockPainted = onScreen.BandPainted;
        record.SampledColor = onScreen.BandColor;
        record.LastSlotPaintOffsetPx = onScreen.SlotOffsetPx;
        record.LastSlotPaintOffsetEpx = onScreen.SlotOffsetEpx;
        record.PaintWaitMs = onScreen.PaintWaitMs;
        record.Settled = onScreen.Settled;
        record.SettleMs = onScreen.SettleMs;
        record.FirstOffsetEpx = onScreen.FirstOffsetEpx;
    }

    /// <summary>Gate (c) after a re-anchor: the 2.5 MB page's outer ScrollViewer at <see cref="ReanchorOffset"/>, its
    /// WebView2 re-anchored around the viewport (waited for), then a slot near the viewport's middle: its overlay vs its
    /// slot, and its paint on screen (window capture, polled) vs its overlay.</summary>
    private async Task ReanchorReadingAsync(
        Window window, HtmlSlotLayer layer, HostedHtmlView view, ScrollViewer scroller, UIElement root,
        Dictionary<string, FrameworkElement> overlays)
    {
        var record = new ReanchorRecord();
        lock (_resultGate)
        {
            _result.Scroll ??= new ScrollRecord();
            _result.Scroll.Reanchor = record;
        }

        await ScrollToAsync(scroller, ReanchorOffset);
        record.Offset = scroller.VerticalOffset;
        record.AnchorWaitMs = await WaitAnchoredAsync(view, scroller);
        if (record.AnchorWaitMs is null)
            record.AnchorError = $"the WebView2 did not cover the viewport within {ScrollLimit.TotalSeconds} s";
        await QaTabProbes.FramesAsync(2);
        record.ReAnchors = view.ReAnchors;
        record.ShiftMethod = view.ShiftMethod;
        record.AnchorTop = view.AnchorTop;
        record.DocShift = await DocShiftAsync(view);
        record.LastReAnchorMs = Round(view.LastReAnchorMs);

        Rect viewport = Viewport(scroller, root);
        if (PickSlot(layer.SlotPlacements(root), viewport) is not { } slot
            || !overlays.TryGetValue(slot.Id, out FrameworkElement? overlay))
        {
            AddError("scroll (c) reanchor", "no slot fully in the viewport for the paint check");
            return;
        }

        record.Slot = slot.Id;
        record.OverlayOffset = Round(Offset(slot));
        WindowPaintRecord onScreen = await WindowPaintAsync(
            window, root, overlays.Values, slot.Slot, overlay, band: null, viewport, "html-run-c-reanchor.png",
            shownFile: null);
        record.Window = onScreen;
        record.CaptureError = onScreen.Error;
        record.PaintOffsetPx = onScreen.SlotOffsetPx;
        record.PaintOffsetEpx = onScreen.SlotOffsetEpx;
        record.PaintWaitMs = onScreen.PaintWaitMs;
        record.Settled = onScreen.Settled;
        record.SettleMs = onScreen.SettleMs;
        record.FirstOffsetEpx = onScreen.FirstOffsetEpx;
    }

    /// <summary>The view's document shift as the page has it (its scroll plus a translateY on the body), to compare
    /// with its <see cref="HostedHtmlView.AnchorTop"/>; null when the host script gave no number.</summary>
    private static async Task<double?> DocShiftAsync(HostedHtmlView view)
    {
        string? result = await view.QaEvaluateAsync(
            "(() => { const t = getComputedStyle(document.body).transform; "
            + "return scrollY + (t && t !== 'none' ? -new DOMMatrixReadOnly(t).m42 : 0); })()");
        return double.TryParse(result, NumberStyles.Float, CultureInfo.InvariantCulture, out double shift)
            ? Math.Round(shift, 2)
            : null;
    }

    /// <summary>Waits, a frame at a time and at most <see cref="ScrollLimit"/>, until no shift is in flight and the
    /// WebView2's laid-out box covers the viewport's part of the page; the ms it took, null when it did not.</summary>
    private static async Task<double?> WaitAnchoredAsync(HostedHtmlView view, ScrollViewer scroller)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (!view.IsReAnchoring && CoversViewport(view, scroller))
                return Ms(clock);
            if (clock.Elapsed >= ScrollLimit)
                return null;
            await QaTabProbes.FramesAsync(1);
        }
    }

    /// <summary>Whether the view's WebView2 (as laid out) covers the part of the page in the outer viewport.</summary>
    private static bool CoversViewport(HostedHtmlView view, ScrollViewer scroller)
    {
        if (scroller.Content is not UIElement content)
            return false;
        FrameworkElement web = view.QaWebView;
        Rect box = web.TransformToVisual(content).TransformBounds(new Rect(0, 0, web.ActualWidth, web.ActualHeight));
        Rect page = view.TransformToVisual(content).TransformBounds(new Rect(0, 0, view.ActualWidth, view.ActualHeight));
        double top = Math.Max(scroller.VerticalOffset, page.Y);
        double bottom = Math.Min(scroller.VerticalOffset + scroller.ViewportHeight, page.Bottom);
        // At the page's end the WebView2 can stop where the document's scroll does, short of the measured height (as
        // HostedHtmlView allows, by at most 100 DIPs): past that there is no document to show.
        return bottom <= top
            || (box.Y <= top + 0.5 && (box.Bottom >= bottom - 0.5 || box.Bottom >= page.Bottom - 100));
    }

    /// <summary>The 2.5 MB page's anchoring at the top level of html-run.json.</summary>
    private void RecordAnchor()
    {
        if (_bigView is not { } view)
            return;
        lock (_resultGate)
        {
            _result.MaxViewDip = view.MaxViewDip;
            _result.ShiftMethod = view.ShiftMethod;
            _result.ReAnchors = view.ReAnchors;
        }
    }

    /// <summary>
    /// What is on screen in the probe window: every overlay hidden (Opacity 0, layout unchanged), then window frames
    /// captured every <see cref="PaintRetry"/> until the target painted in <see cref="SettleReadings"/> frames in a row
    /// over at least <see cref="SettleSpan"/> with the same slot offset (within 0.5 px: settled; a frame of a re-anchor
    /// not yet composited can show the target misplaced, for more than one poll under load) or
    /// <see cref="SettleLimit"/> passed (the last frame saved as <paramref name="bareFile"/> when given; the record's
    /// slot offset is the last frame's, the first painted frame's kept as <c>firstOffsetPx/Epx</c>), the overlays
    /// shown again and, with <paramref name="shownFile"/>,
    /// one more frame saved as it. The target: <paramref name="slot"/>'s paint (#00ff00, looked for around the slot's
    /// rect, window-content DIPs) with every edge compared to <paramref name="slotOverlay"/>'s laid-out rect (the slot's
    /// own rect when the overlay is not arranged), and <paramref name="band"/> (the end band's visible part) #ff00ff at
    /// all 25 samples of a 5 x 5 grid. Also the color at <paramref name="viewport"/>'s centre. Never throws: a failure is
    /// the record's error.
    /// </summary>
    private async Task<WindowPaintRecord> WindowPaintAsync(
        Window window, UIElement root, IEnumerable<FrameworkElement> overlays, Rect? slot, FrameworkElement? slotOverlay,
        Rect? band, Rect viewport, string? bareFile, string? shownFile)
    {
        var record = new WindowPaintRecord();
        List<FrameworkElement> hidden = [.. overlays];
        try
        {
            foreach (FrameworkElement overlay in hidden)
                overlay.Opacity = 0;
            await QaTabProbes.FramesAsync(2);
            var clock = Stopwatch.StartNew();
            WindowFrame frame;
            int attempts = 0;
            bool painted;
            bool settled = false;
            // The painted readings in a row that agree within 0.5 px, oldest first: (ms, offset).
            var agreeing = new List<(double Ms, double Offset)>();
            double? firstPaintedMs = null;
            while (true)
            {
                frame = await CaptureWindowAsync(window, root, record);
                attempts++;
                painted = MeasureFrame(frame, record, slot, slotOverlay, root, band, viewport);
                record.Frames.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{Ms(clock):0.#} ms: painted {painted}, box {record.PaintedPx}, offset {record.SlotOffsetPx} px"));
                if (painted)
                {
                    if (firstPaintedMs is null)
                    {
                        firstPaintedMs = Ms(clock);
                        record.FirstOffsetPx = record.SlotOffsetPx;
                        record.FirstOffsetEpx = record.SlotOffsetEpx;
                        record.FirstExpectedPx = record.ExpectedPx;
                        record.FirstPaintedPx = record.PaintedPx;
                    }

                    // No slot to place (a band alone): painted frames in a row settle it.
                    double offset = record.SlotOffsetPx ?? 0;
                    agreeing.Add((Ms(clock), offset));
                    while (agreeing.Max(r => r.Offset) - agreeing.Min(r => r.Offset) > 0.5)
                        agreeing.RemoveAt(0);
                    settled = agreeing.Count >= SettleReadings
                        && agreeing[^1].Ms - agreeing[0].Ms >= SettleSpan.TotalMilliseconds;
                }
                else
                {
                    agreeing.Clear();
                }

                if (settled || clock.Elapsed >= SettleLimit)
                    break;
                await Task.Delay(PaintRetry);
            }

            record.Attempts = attempts;
            record.Painted = painted;
            record.Settled = settled;
            record.PaintWaitMs = firstPaintedMs;
            record.SettleMs = settled && firstPaintedMs is { } first ? Round(Ms(clock) - first) : null;
            if (bareFile is not null)
            {
                await frame.SaveAsync(Path.Combine(_folder, bareFile));
                record.PngFile = bareFile;
            }
        }
        catch (Exception error)
        {
            record.Error = $"{error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)} (0x{error.HResult:X8})";
        }
        finally
        {
            foreach (FrameworkElement overlay in hidden)
                overlay.Opacity = 1;
        }

        if (shownFile is not null)
        {
            try
            {
                await QaTabProbes.FramesAsync(3);
                await Task.Delay(TimeSpan.FromMilliseconds(200));
                WindowFrame shown = await CaptureWindowAsync(window, root, new WindowPaintRecord());
                await shown.SaveAsync(Path.Combine(_folder, shownFile));
                record.ShownPngFile = shownFile;
            }
            catch (Exception error)
            {
                record.ShownError = $"{error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
            }
        }

        return record;
    }

    /// <summary>Reads one frame into <paramref name="record"/> (every field set again); true when the target painted:
    /// the slot's green found (when a slot is given) and the band all magenta (when a band is given).</summary>
    private static bool MeasureFrame(
        WindowFrame frame, WindowPaintRecord record, Rect? slot, FrameworkElement? slotOverlay, UIElement root,
        Rect? band, Rect viewport)
    {
        record.ViewportCenterColor = frame.Color(viewport.X + viewport.Width / 2, viewport.Y + viewport.Height / 2);
        bool painted = true;
        if (slot is { } s)
        {
            Rect compared = s;
            record.ComparedTo = "slot";
            if (slotOverlay is { ActualWidth: > 0, ActualHeight: > 0 })
            {
                compared = slotOverlay.TransformToVisual(root)
                    .TransformBounds(new Rect(0, 0, slotOverlay.ActualWidth, slotOverlay.ActualHeight));
                record.ComparedTo = "overlay";
            }

            (double left, double top, double right, double bottom) = frame.Map(compared);
            (double sl, double st, double sr, double sb) = frame.Map(s);
            record.ExpectedPx = string.Create(
                CultureInfo.InvariantCulture, $"{left:0.##},{top:0.##},{right - left:0.##},{bottom - top:0.##}");
            record.SlotCenterColor = frame.Color(s.X + s.Width / 2, s.Y + s.Height / 2);
            (int X, int Y, int W, int H)? green = frame.Box(
                (int)Math.Floor(Math.Min(left, sl)) - PaintMargin, (int)Math.Floor(Math.Min(top, st)) - PaintMargin,
                (int)Math.Ceiling(Math.Max(right, sr)) + PaintMargin, (int)Math.Ceiling(Math.Max(bottom, sb)) + PaintMargin,
                IsSlotGreen);
            record.SlotTopOffsetPx = null;
            record.SlotOffsetPx = null;
            record.SlotOffsetEpx = null;
            if (green is { } g)
            {
                record.PaintedPx = string.Create(CultureInfo.InvariantCulture, $"{g.X},{g.Y},{g.W},{g.H}");
                double offset = new[]
                {
                    Math.Abs(g.X - left), Math.Abs(g.Y - top), Math.Abs(g.X + g.W - right), Math.Abs(g.Y + g.H - bottom),
                }.Max();
                record.SlotTopOffsetPx = Round(Math.Abs(g.Y - top));
                record.SlotOffsetPx = Round(offset);
                record.SlotOffsetEpx = Round(offset / frame.Scale);
            }
            else
            {
                record.PaintedPx = "none";
                painted = false;
            }
        }

        if (band is { } b)
        {
            Rect inner = new(b.X + BandInset, b.Y + BandInset,
                Math.Max(0, b.Width - 2 * BandInset), Math.Max(0, b.Height - 2 * BandInset));
            int samples = 0, magenta = 0;
            record.BandColor = null;
            for (int row = 0; row < 5; row++)
            {
                for (int column = 0; column < 5; column++)
                {
                    double x = frame.OffsetX + (inner.X + inner.Width * column / 4) * frame.Scale;
                    double y = frame.OffsetY + (inner.Y + inner.Height * row / 4) * frame.Scale;
                    if (!frame.TryPixel((int)Math.Round(x), (int)Math.Round(y), out byte red, out byte green, out byte blue))
                        continue;
                    samples++;
                    if (red >= 239 && green <= 16 && blue >= 239)
                        magenta++;
                    if (row == 2 && column == 2)
                        record.BandColor = Hex(red, green, blue);
                }
            }

            record.BandSamples = samples;
            record.BandMagentaSamples = magenta;
            record.BandCenterPx = string.Create(CultureInfo.InvariantCulture,
                $"{frame.OffsetX + (inner.X + inner.Width / 2) * frame.Scale:0},{frame.OffsetY + (inner.Y + inner.Height / 2) * frame.Scale:0}");
            record.BandPainted = samples == 25 && magenta == 25;
            if (samples < 25)
                record.BandColor ??= "outside the capture";
            painted &= record.BandPainted == true;
        }

        return painted;
    }

    private static string Hex(byte red, byte green, byte blue) =>
        string.Create(CultureInfo.InvariantCulture, $"#{red:x2}{green:x2}{blue:x2}");

    /// <summary>
    /// One frame of the probe window (Windows.Graphics.Capture, cursor off; the capture border is left as the system
    /// draws it, never sampled: only the client area's inside is read), its pixels read through Win2D, and the client
    /// area's offset in it: the frame covers the window's visible bounds (DWMWA_EXTENDED_FRAME_BOUNDS) or, when its size
    /// says so, the whole window rect; the client origin comes from ClientToScreen. Throws on any failure.
    /// </summary>
    private static async Task<WindowFrame> CaptureWindowAsync(Window window, UIElement root, WindowPaintRecord record)
    {
        var clock = Stopwatch.StartNew();
        if (!GraphicsCaptureSession.IsSupported())
            throw new NotSupportedException("Windows.Graphics.Capture is not supported here");
        nint hwnd = WindowNative.GetWindowHandle(window);
        GraphicsCaptureItem item = GraphicsCaptureItem.TryCreateFromWindowId(new Windows.UI.WindowId(window.AppWindow.Id.Value))
            ?? throw new InvalidOperationException("no capture item for the probe window");
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        using Direct3D11CaptureFramePool pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, item.Size);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.FrameArrived += (_, _) => arrived.TrySetResult();
        using GraphicsCaptureSession session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        session.StartCapture();
        await WithTimeout(arrived.Task, FrameLimit, "a window capture frame");
        using Direct3D11CaptureFrame frame = pool.TryGetNextFrame()
            ?? throw new InvalidOperationException("the frame pool gave no frame");
        using CanvasBitmap bitmap = CanvasBitmap.CreateFromDirect3D11Surface(device, frame.Surface);
        byte[] pixels = bitmap.GetPixelBytes();
        int surfaceWidth = (int)bitmap.SizeInPixels.Width, surfaceHeight = (int)bitmap.SizeInPixels.Height;
        SizeInt32 content = frame.ContentSize;
        int width = Math.Min(surfaceWidth, content.Width), height = Math.Min(surfaceHeight, content.Height);
        record.CaptureSize = string.Create(CultureInfo.InvariantCulture, $"{width},{height}");
        record.CaptureMs = Ms(clock);

        int[] frameBounds = new int[4], windowRect = new int[4], origin = new int[2];
        if (DwmGetWindowAttribute(hwnd, ExtendedFrameBounds, frameBounds, sizeof(int) * 4) != 0)
            throw new InvalidOperationException("DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS) failed");
        if (!GetWindowRect(hwnd, windowRect) || !ClientToScreen(hwnd, origin))
            throw new InvalidOperationException("GetWindowRect or ClientToScreen failed");
        record.FrameBounds = Box(frameBounds);
        record.WindowRect = Box(windowRect);
        record.ClientOrigin = string.Create(CultureInfo.InvariantCulture, $"{origin[0]},{origin[1]}");
        int[] from = frameBounds;
        record.Origin = "frame bounds";
        if (width != frameBounds[2] - frameBounds[0])
        {
            if (width == windowRect[2] - windowRect[0])
            {
                from = windowRect;
                record.Origin = "window rect";
            }
            else
            {
                record.Origin = "frame bounds (the capture's width matches neither)";
            }
        }

        double scale = root.XamlRoot?.RasterizationScale ?? 1;
        var captured = new WindowFrame(
            pixels, surfaceWidth, surfaceHeight, width, height, origin[0] - from[0], origin[1] - from[1], scale);
        record.ClientOffset = string.Create(CultureInfo.InvariantCulture, $"{captured.OffsetX},{captured.OffsetY}");
        record.Scale = scale;
        return captured;
    }

    private static string Box(int[] rect) =>
        string.Create(CultureInfo.InvariantCulture, $"{rect[0]},{rect[1]},{rect[2] - rect[0]},{rect[3] - rect[1]}");

    /// <summary>A slot's fill (#00ff00) alone or blended half with any background.</summary>
    private static bool IsSlotGreen(byte red, byte green, byte blue) =>
        green >= SlotGreenMin && green - Math.Max(red, blue) >= 96;

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, [Out] int[] value, int size);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, [Out] int[] rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hwnd, [In, Out] int[] point);

    /// <summary>A captured window frame: BGRA pixels (rows of <see cref="Stride"/> pixels, <c>rows</c> of them), the
    /// content's size, the client area's offset in it and the DIP scale.</summary>
    private sealed class WindowFrame(
        byte[] pixels, int stride, int rows, int width, int height, int offsetX, int offsetY, double scale)
    {
        public int Stride { get; } = stride;
        public int OffsetX { get; } = offsetX;
        public int OffsetY { get; } = offsetY;
        public double Scale { get; } = scale;

        /// <summary>A window-content DIP rect in frame pixels: left, top, right, bottom.</summary>
        public (double Left, double Top, double Right, double Bottom) Map(Rect dips) => (
            OffsetX + dips.X * Scale, OffsetY + dips.Y * Scale, OffsetX + dips.Right * Scale, OffsetY + dips.Bottom * Scale);

        public bool TryPixel(int x, int y, out byte red, out byte green, out byte blue)
        {
            red = green = blue = 0;
            if (x < 0 || y < 0 || x >= width || y >= height)
                return false;
            int i = (y * Stride + x) * 4;
            (blue, green, red) = (pixels[i], pixels[i + 1], pixels[i + 2]);
            return true;
        }

        /// <summary>The color at a window-content DIP point; "outside" when it is not in the frame.</summary>
        public string Color(double x, double y) =>
            TryPixel((int)Math.Round(OffsetX + x * Scale), (int)Math.Round(OffsetY + y * Scale), out byte r, out byte g, out byte b)
                ? Hex(r, g, b)
                : "outside";

        /// <summary>The bounding box of the matching pixels in [left, right) x [top, bottom), clipped; null when none.</summary>
        public (int X, int Y, int W, int H)? Box(int left, int top, int right, int bottom, Func<byte, byte, byte, bool> match)
        {
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            for (int y = Math.Max(0, top); y < Math.Min(height, bottom); y++)
            {
                for (int x = Math.Max(0, left); x < Math.Min(width, right); x++)
                {
                    int i = (y * Stride + x) * 4;
                    if (!match(pixels[i + 2], pixels[i + 1], pixels[i]))
                        continue;
                    minX = Math.Min(minX, x);
                    minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x);
                    maxY = Math.Max(maxY, y);
                }
            }

            return maxX < 0 ? null : (minX, minY, maxX - minX + 1, maxY - minY + 1);
        }

        /// <summary>The whole frame as a PNG.</summary>
        public async Task SaveAsync(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using CanvasBitmap bitmap = CanvasBitmap.CreateFromBytes(
                CanvasDevice.GetSharedDevice(), pixels, Stride, rows, DirectXPixelFormat.B8G8R8A8UIntNormalized);
            await bitmap.SaveAsync(path, CanvasBitmapFileFormat.Png);
        }
    }

    /// <summary>
    /// The diagnostics after gate (f): the big page's paint swept over outer offsets (each re-anchor waited for, then a
    /// slot near each viewport's middle polled for its paint on screen; graded with (f)), and, not graded, a short page
    /// in a second layer below a 20,000 and a 190,000 DIP spacer in the same ScrollViewer, and whether a host script
    /// can scroll the prlike page itself.
    /// <c>maxTextureHint</c>: the deepest painted point of the big page, physical px from its top ((offset + viewport
    /// height) x scale) of the highest offset that painted.
    /// </summary>
    private async Task DiagAsync(
        Window window, HtmlSlotLayer layer, ScrollViewer scroller, UIElement root,
        Dictionary<string, FrameworkElement> overlays, Border spacer, Panel farHost, string prLikeKey, QaCannedPage small)
    {
        var record = new DiagRecord();
        lock (_resultGate)
            _result.Diag = record;
        double scale = root.XamlRoot?.RasterizationScale ?? 1;

        _step = "diag sweep";
        if (string.Equals(layer.PageKey, "big", StringComparison.Ordinal))
        {
            double[] offsets = [0, 4000, 8000, 8300, 9000, 16000, 50000, 100000, double.PositiveInfinity];
            foreach (double wanted in offsets)
            {
                var sweep = new SweepRecord { Wanted = double.IsFinite(wanted) ? wanted : null, End = !double.IsFinite(wanted) };
                lock (_resultGate)
                    record.Sweep.Add(sweep);
                try
                {
                    await ScrollToAsync(scroller, double.IsFinite(wanted) ? wanted : scroller.ScrollableHeight);
                    if (layer.View is { } bigView)
                    {
                        sweep.AnchorWaitMs = await WaitAnchoredAsync(bigView, scroller);
                        sweep.AnchorTop = bigView.AnchorTop;
                        sweep.DocShift = await DocShiftAsync(bigView);
                    }

                    await QaTabProbes.FramesAsync(2);
                    sweep.Offset = scroller.VerticalOffset;
                    Rect viewport = Viewport(scroller, root);
                    if (PickSlot(layer.SlotPlacements(root), viewport) is not { } slot)
                    {
                        sweep.Error = "no slot fully in view";
                        continue;
                    }

                    sweep.Slot = slot.Id;
                    WindowPaintRecord paint = await WindowPaintAsync(window, root, overlays.Values, slot.Slot,
                        overlays.GetValueOrDefault(slot.Id), band: null, viewport, bareFile: null, shownFile: null);
                    sweep.Painted = paint.Painted;
                    sweep.PaintWaitMs = paint.PaintWaitMs;
                    sweep.SlotPaintOffsetEpx = paint.SlotOffsetEpx;
                    sweep.Settled = paint.Settled;
                    sweep.SettleMs = paint.SettleMs;
                    sweep.FirstOffsetEpx = paint.FirstOffsetEpx;
                    sweep.Window = paint;
                    sweep.ViewportCenterColor = paint.ViewportCenterColor;
                    sweep.Error = paint.Error;
                    if (paint.Painted == true)
                    {
                        double depth = Math.Round((scroller.VerticalOffset + scroller.ViewportHeight) * scale);
                        record.MaxTextureHint = Math.Max(record.MaxTextureHint ?? 0, depth);
                    }
                }
                catch (Exception error)
                {
                    sweep.Error = $"{error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                }
            }
        }
        else
        {
            record.SweepError = "the big page is not shown";
        }

        _step = "diag host scroll";
        record.HostScroll = await HostScrollAsync(layer, prLikeKey);

        // The main layer shows a short page (the hostile one, parked), so the far layer sits right below the spacer.
        _step = "diag far view";
        layer.TryShowParked(QaHtmlPages.HostileKey);
        await QaTabProbes.FramesAsync(3);
        var far = new HtmlSlotLayer { HorizontalAlignment = HorizontalAlignment.Left };
        var farOverlays = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal);
        try
        {
            farHost.Children.Add(far);
            foreach (double height in new[] { 20_000.0, 190_000.0 })
            {
                var farRecord = new FarRecord { Spacer = height };
                lock (_resultGate)
                    record.Far.Add(farRecord);
                try
                {
                    spacer.Height = height;
                    if (far.View is null)
                    {
                        await WithTimeout(far.ShowPageAsync("far-small", small.Html, QaHtmlPages.Stylesheet), LoadLimit,
                            "the far page loaded");
                        HostedHtmlView farView = far.View ?? throw new InvalidOperationException("no far page");
                        foreach (string id in farView.SlotRects.Keys)
                        {
                            Border overlay = OverlayBorder();
                            farOverlays[id] = overlay;
                            far.SetSlotContent(id, overlay);
                        }
                    }

                    await QaTabProbes.FramesAsync(3);
                    Rect farBox = far.TransformToVisual(scroller.Content as UIElement)
                        .TransformBounds(new Rect(0, 0, far.ActualWidth, far.ActualHeight));
                    await ScrollToAsync(scroller, farBox.Y);
                    await QaTabProbes.FramesAsync(2);
                    farRecord.Offset = scroller.VerticalOffset;
                    farRecord.LayerTop = Round(farBox.Y);
                    Rect viewport = Viewport(scroller, root);
                    if (PickSlot(far.SlotPlacements(root), viewport) is not { } slot)
                    {
                        farRecord.Error = "no far slot fully in view";
                        continue;
                    }

                    farRecord.Slot = slot.Id;
                    WindowPaintRecord paint = await WindowPaintAsync(window, root, farOverlays.Values, slot.Slot,
                        farOverlays.GetValueOrDefault(slot.Id), band: null, viewport, bareFile: null, shownFile: null);
                    farRecord.FarPainted = paint.Painted;
                    farRecord.FarPaintOffsetEpx = paint.SlotOffsetEpx;
                    farRecord.PaintWaitMs = paint.PaintWaitMs;
                    farRecord.ViewportCenterColor = paint.ViewportCenterColor;
                    farRecord.Error = paint.Error;
                }
                catch (Exception error)
                {
                    farRecord.Error = $"{error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                }
            }
        }
        finally
        {
            far.Close();
            farHost.Children.Remove(far);
            spacer.Height = 0;
            await ScrollToAsync(scroller, 0);
        }

        _step = "diag leak";
        await LeakDiagAsync(record, farHost);
    }

    /// <summary>diag.leak (not graded): which hostile element kinds open a socket outside WebResourceRequested. One
    /// small page per kind (<see cref="QaHtmlPages.LeakKinds"/>, a control with none among them), each naming a fresh
    /// loopback listener of its own, shown in a layer of its own (the main layer's parked pages stay), then
    /// <see cref="LeakWait"/> and the listener's connections and request lines.</summary>
    private async Task LeakDiagAsync(DiagRecord record, Panel host)
    {
        var leak = new HtmlSlotLayer { HorizontalAlignment = HorizontalAlignment.Left };
        try
        {
            host.Children.Add(leak);
            foreach (string kind in QaHtmlPages.LeakKinds)
            {
                var row = new LeakRecord { Kind = kind };
                lock (_resultGate)
                    record.Leak.Add(row);
                string? failure = null;
                LoopbackListener? loopback = StartLoopback(message => failure ??= message);
                if (loopback is null)
                {
                    row.Error = failure;
                    continue;
                }

                row.Port = loopback.Port;
                try
                {
                    QaCannedPage page = QaHtmlPages.Leak(kind, loopback.Port);
                    await WithTimeout(leak.ShowPageAsync(page.Key, page.Html, QaHtmlPages.Stylesheet), LoadLimit,
                        $"the leak page {kind} loaded");
                    await Task.Delay(LeakWait);
                    var clock = Stopwatch.StartNew();
                    while (loopback.Reading && clock.Elapsed < LeakReadWait)
                        await Task.Delay(Poll);
                }
                catch (Exception error)
                {
                    row.Error = $"{error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
                }

                lock (_resultGate)
                {
                    row.Connections = loopback.Connections;
                    row.RequestLines = [.. loopback.Hits.Select(h => h.FirstBytes)];
                    row.Error ??= failure;
                }
            }
        }
        finally
        {
            leak.Close();
            host.Children.Remove(leak);
        }
    }

    /// <summary>Whether a host script scrolls the prlike page itself (its html and body have overflow hidden; its
    /// WebView2 is as tall as the page, or bounded and anchored): window.scrollTo and scrollingElement.scrollTop, each
    /// read back with a slot's move, then put back where the view's anchor wants it (its <see
    /// cref="HostedHtmlView.AnchorTop"/> with the scroll shift, 0 with the translateY one, recorded as
    /// <c>wantedY</c>); <c>resetY</c> the scroll after both (equal to <c>wantedY</c>).</summary>
    private async Task<HostScrollRecord> HostScrollAsync(HtmlSlotLayer layer, string prLikeKey)
    {
        var record = new HostScrollRecord();
        try
        {
            if (!layer.TryShowParked(prLikeKey))
            {
                record.Error = "the prlike page is not parked";
                return record;
            }

            await QaTabProbes.FramesAsync(3);
            HostedHtmlView view = layer.View ?? throw new InvalidOperationException("no page shown");
            var settle = Stopwatch.StartNew();
            while (view.IsReAnchoring && settle.Elapsed < ScrollLimit)
                await QaTabProbes.FramesAsync(1);
            record.AnchorTop = view.AnchorTop;
            record.ShiftMethod = view.ShiftMethod;
            double wanted = string.Equals(view.ShiftMethod, "transform", StringComparison.Ordinal) ? 0 : view.AnchorTop;
            record.WantedY = wanted;
            string back = wanted.ToString("0.###", CultureInfo.InvariantCulture);
            const string Measure = "const s = document.querySelector('[data-slot=\"avatar-d\"]'); "
                + "const before = s.getBoundingClientRect().top; ";
            (record.ScrollToY, record.ScrollToMoved) = ParseScroll(await view.QaEvaluateAsync(
                "(() => { " + Measure + "window.scrollTo(0, 5000); const y = window.scrollY; "
                + "const moved = before - s.getBoundingClientRect().top; window.scrollTo(0, " + back + "); "
                + "return {y, moved}; })()"));
            (record.ScrollTopY, record.ScrollTopMoved) = ParseScroll(await view.QaEvaluateAsync(
                "(() => { " + Measure + "const e = document.scrollingElement; e.scrollTop = 5000; "
                + "const y = e.scrollTop; const moved = before - s.getBoundingClientRect().top; e.scrollTop = " + back
                + "; return {y, moved}; })()"));
            record.ResetY = ParseScroll(await view.QaEvaluateAsync("(() => ({y: window.scrollY, moved: 0}))()")).Y;
        }
        catch (Exception error)
        {
            record.Error = $"{error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}";
        }

        return record;
    }

    /// <summary>A host script's <c>{y, moved}</c>; nulls for anything else.</summary>
    private static (double? Y, double? Moved) ParseScroll(string? json)
    {
        if (string.IsNullOrEmpty(json) || json == "null")
            return (null, null);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement e = document.RootElement;
            return e.ValueKind == JsonValueKind.Object
                ? (e.GetProperty("y").GetDouble(), e.GetProperty("moved").GetDouble())
                : (null, null);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException
                                          or FormatException)
        {
            return (null, null);
        }
    }

    /// <summary>The native view put on every slot: semi-transparent red, a yellow edge, not hit-testable.</summary>
    private static Border OverlayBorder() => new()
    {
        Background = new SolidColorBrush(ColorHelper.FromArgb(0x99, 0xFF, 0x40, 0x40)),
        BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(0xFF, 0xFF, 0xFF, 0x00)),
        BorderThickness = new Thickness(1),
        IsHitTestVisible = false,
    };

    /// <summary>Gate (e) and the link click (interactive only): the hostile page at the top, <c>HTMLRUN READY</c> with
    /// the WebView2's box, then up to <see cref="InteractiveLimit"/> for a real wheel and a real click.</summary>
    private async Task InteractiveAsync(
        Window window, HtmlSlotLayer layer, ScrollViewer scroller, UIElement root, TextBlock status, QaCannedPage hostile)
    {
        var record = new InteractiveRecord();
        lock (_resultGate)
            _result.Interactive = record;
        await layer.ShowPageAsync(hostile.Key, hostile.Html, QaHtmlPages.Stylesheet);
        layer.ClearSlots();
        HostedHtmlView view = layer.View ?? throw new InvalidOperationException("no page shown");
        await ScrollToAsync(scroller, 0);
        await QaTabProbes.FramesAsync(3);

        (record.ClientBox, record.ScreenBox) = ReadyBoxes(window, root, scroller, view);

        HostedHtmlCounters start = view.Counters;
        int recordedBefore = BrowserLaunch.Recorded.Count(IsQaLink);
        record.OffsetBefore = scroller.VerticalOffset;
        status.Text = "HTMLRUN READY webview client px " + record.ClientBox + " screen px " + record.ScreenBox
            + " (click QA LINK, then wheel over the page)";

        var clock = Stopwatch.StartNew();
        bool wheel = false, link = false;
        while (clock.Elapsed < InteractiveLimit)
        {
            wheel = scroller.VerticalOffset != record.OffsetBefore
                && view.Counters.WheelForwarded - start.WheelForwarded >= 1;
            link = BrowserLaunch.Recorded.Count(IsQaLink) - recordedBefore >= 1;
            if (wheel && link)
                break;
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        HostedHtmlCounters counters = Delta(view.Counters, start);
        record.WaitMs = Ms(clock);
        record.OffsetAfter = scroller.VerticalOffset;
        record.WheelForwarded = counters.WheelForwarded;
        record.LinksHandedOff = counters.LinksHandedOff;
        record.QaLinkRecorded = BrowserLaunch.Recorded.Count(IsQaLink) - recordedBefore;
        lock (_resultGate)
        {
            _result.Wheel = wheel ? "ok" : "timeout";
            _result.LinkClick = link ? "ok" : "timeout";
        }
    }

    /// <summary>The part of <paramref name="element"/> in the outer ScrollViewer's viewport, as client px and screen px
    /// (the screen box assumes equal side borders and the rest of the frame above the client area).</summary>
    private static (string Client, string Screen) ReadyBoxes(
        Window window, UIElement root, ScrollViewer scroller, FrameworkElement element)
    {
        double scale = root.XamlRoot?.RasterizationScale ?? 1;
        Rect box = element.TransformToVisual(root)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        Rect visible = box;
        visible.Intersect(Viewport(scroller, root));
        PointInt32 position = window.AppWindow.Position;
        SizeInt32 outer = window.AppWindow.Size;
        SizeInt32 client = window.AppWindow.ClientSize;
        int border = Math.Max(0, (outer.Width - client.Width) / 2);
        int top = Math.Max(0, outer.Height - client.Height - border);
        int x = (int)Math.Round(visible.X * scale), y = (int)Math.Round(visible.Y * scale);
        int w = (int)Math.Round(visible.Width * scale), h = (int)Math.Round(visible.Height * scale);
        return (string.Create(CultureInfo.InvariantCulture, $"{x},{y},{w},{h}"),
            string.Create(CultureInfo.InvariantCulture, $"{position.X + border + x},{position.Y + top + y},{w},{h}"));
    }

    /// <summary>Gate (e)'s second wheel (interactive only): the 2.5 MB page at <see cref="ReanchorOffset"/> (its WebView2
    /// re-anchored there), <c>HTMLRUN READY2</c> with the WebView2's box, then up to <see cref="Wheel2Limit"/> for a
    /// real wheel over it that moves the outer ScrollViewer through the view's forwarding.</summary>
    private async Task Wheel2Async(
        Window window, HtmlSlotLayer layer, ScrollViewer scroller, UIElement root, TextBlock status)
    {
        var record = new Wheel2Record();
        lock (_resultGate)
            _result.Wheel2 = record;
        QaCannedPage big = _big ?? await Task.Run(QaHtmlPages.Big);
        await WithTimeout(
            layer.ShowPageAsync(big.Key, big.Html, QaHtmlPages.Stylesheet), BigLoadLimit, "the big page shown again");
        HostedHtmlView view = layer.View ?? throw new InvalidOperationException("no page shown");
        await QaTabProbes.FramesAsync(3);
        await ScrollToAsync(scroller, ReanchorOffset);
        record.AnchorWaitMs = await WaitAnchoredAsync(view, scroller);
        await QaTabProbes.FramesAsync(3);
        (record.ClientBox, record.ScreenBox) = ReadyBoxes(window, root, scroller, view.QaWebView);

        HostedHtmlCounters start = view.Counters;
        int reAnchorsBefore = view.ReAnchors;
        record.OffsetBefore = scroller.VerticalOffset;
        status.Text = "HTMLRUN READY2 webview client px " + record.ClientBox + " screen px " + record.ScreenBox
            + " (wheel over the page)";

        var clock = Stopwatch.StartNew();
        bool wheel = false;
        while (clock.Elapsed < Wheel2Limit)
        {
            wheel = scroller.VerticalOffset != record.OffsetBefore
                && view.Counters.WheelForwarded - start.WheelForwarded >= 1;
            if (wheel)
                break;
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        record.WaitMs = Ms(clock);
        record.OffsetAfter = scroller.VerticalOffset;
        record.WheelForwarded = view.Counters.WheelForwarded - start.WheelForwarded;
        record.ReAnchors = view.ReAnchors - reAnchorsBefore;
        record.AnchorTop = view.AnchorTop;
        record.Result = wheel ? "ok" : "timeout";
    }

    /// <summary>Captures the page's preview PNG (CapturePreviewAsync; saved as <paramref name="fileName"/> when given),
    /// then finds <paramref name="overlay"/>'s
    /// slot paint (#00ff00) around its expected pixels and, with <paramref name="endBand"/>, samples the band's middle.
    /// Pixel coordinates map from the page's DIPs, less the WebView2's anchor (the preview is the WebView2's), by the
    /// PNG's width over the view's.</summary>
    private async Task<PaintRecord> PaintCheckAsync(
        HostedHtmlView view, Rect? slotInView, FrameworkElement? overlay, string? fileName, Rect? endBand)
    {
        double anchor = view.AnchorTop;
        var record = new PaintRecord { ViewWidth = view.ActualWidth, ViewHeight = view.QaWebView.ActualHeight };
        using var stream = new InMemoryRandomAccessStream();
        var clock = Stopwatch.StartNew();
        try
        {
            if (!await WithTimeout(view.QaCapturePngAsync(stream), CaptureLimit, "CapturePreviewAsync"))
            {
                record.CaptureError = "no WebView2 to capture";
                return record;
            }
        }
        catch (Exception error)
        {
            record.CaptureError = $"{error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)} (0x{error.HResult:X8})";
            return record;
        }

        record.CaptureMs = Ms(clock);
        record.PngBytes = (long)stream.Size;
        try
        {
            if (fileName is not null)
            {
                string path = Path.Combine(_folder, fileName);
                Directory.CreateDirectory(_folder);
                stream.Seek(0);
                await using (FileStream file = File.Create(path))
                    await stream.AsStreamForRead().CopyToAsync(file);
                record.PngFile = fileName;
            }

            stream.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream);
            int width = (int)decoder.PixelWidth, height = (int)decoder.PixelHeight;
            record.PngWidth = width;
            record.PngHeight = height;
            if (width == 0 || view.ActualWidth <= 0)
            {
                record.CaptureError = "empty capture";
                return record;
            }

            double sx = width / view.ActualWidth;
            record.CaptureScaleX = Math.Round(sx, 4);
            record.CaptureScaleY = record.ViewHeight > 0 ? Math.Round(height / record.ViewHeight, 4) : null;

            if (slotInView is { } slotInPage)
            {
                var slotRect = new Rect(slotInPage.X, slotInPage.Y - anchor, slotInPage.Width, slotInPage.Height);
                // Looked for around the slot and its overlay; compared with the overlay once it is arranged.
                Rect o = slotRect;
                record.ComparedTo = "slot";
                if (overlay is { ActualWidth: > 0, ActualHeight: > 0 })
                {
                    o = overlay.TransformToVisual(view)
                        .TransformBounds(new Rect(0, 0, overlay.ActualWidth, overlay.ActualHeight));
                    o.Y -= anchor;
                    record.ComparedTo = "overlay";
                }

                double left = o.X * sx, topPx = o.Y * sx, right = o.Right * sx, bottom = o.Bottom * sx;
                record.ExpectedPx = string.Create(
                    CultureInfo.InvariantCulture, $"{left:0.##},{topPx:0.##},{right - left:0.##},{bottom - topPx:0.##}");
                (int X, int Y, int W, int H)? found = await GreenBoxAsync(
                    decoder, (int)Math.Floor(Math.Min(left, slotRect.X * sx)) - PaintMargin,
                    (int)Math.Floor(Math.Min(topPx, slotRect.Y * sx)) - PaintMargin,
                    (int)Math.Ceiling(Math.Max(right, slotRect.Right * sx)) + PaintMargin,
                    (int)Math.Ceiling(Math.Max(bottom, slotRect.Bottom * sx)) + PaintMargin);
                if (found is { } g)
                {
                    record.PaintedPx = string.Create(CultureInfo.InvariantCulture, $"{g.X},{g.Y},{g.W},{g.H}");
                    double offset = new[]
                    {
                        Math.Abs(g.X - left), Math.Abs(g.Y - topPx), Math.Abs(g.X + g.W - right),
                        Math.Abs(g.Y + g.H - bottom),
                    }.Max();
                    record.OffsetPx = Round(offset);
                    record.OffsetEpx = Round(offset / sx);
                }
                else
                {
                    record.PaintedPx = "none";
                }
            }

            if (endBand is { } band)
            {
                int cx = (int)Math.Round((band.X + band.Width / 2) * sx);
                int cy = (int)Math.Round((band.Y - anchor + band.Height / 2) * sx);
                record.BandCenterPx = string.Create(CultureInfo.InvariantCulture, $"{cx},{cy}");
                if (cx - 4 < 0 || cy - 4 < 0 || cx + 5 > width || cy + 5 > height)
                {
                    record.BandPainted = false;
                    record.BandColor = "outside the capture";
                }
                else
                {
                    byte[] pixels = await CropAsync(decoder, cx - 4, cy - 4, 9, 9);
                    int magenta = 0;
                    for (int i = 0; i < 81; i++)
                    {
                        if (IsMagenta(pixels, i * 4))
                            magenta++;
                    }

                    int center = (4 * 9 + 4) * 4;
                    record.BandColor = string.Create(CultureInfo.InvariantCulture,
                        $"#{pixels[center + 2]:x2}{pixels[center + 1]:x2}{pixels[center]:x2}");
                    record.BandMagentaPixels = magenta;
                    record.BandPainted = IsMagenta(pixels, center) && magenta >= 72;
                }
            }
        }
        catch (Exception error)
        {
            record.CaptureError = $"decode: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)} (0x{error.HResult:X8})";
        }

        return record;
    }

    /// <summary>The bounding box of the slot-green pixels in the crop (clipped to the image); null when none.</summary>
    private static async Task<(int X, int Y, int W, int H)?> GreenBoxAsync(
        BitmapDecoder decoder, int left, int top, int right, int bottom)
    {
        left = Math.Max(0, left);
        top = Math.Max(0, top);
        right = Math.Min((int)decoder.PixelWidth, right);
        bottom = Math.Min((int)decoder.PixelHeight, bottom);
        if (right <= left || bottom <= top)
            return null;
        int w = right - left, h = bottom - top;
        byte[] pixels = await CropAsync(decoder, left, top, w, h);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                byte blue = pixels[i], green = pixels[i + 1], red = pixels[i + 2];
                if (green < SlotGreenMin || green - Math.Max(red, blue) < 96)
                    continue;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }

        return maxX < 0 ? null : (left + minX, top + minY, maxX - minX + 1, maxY - minY + 1);
    }

    /// <summary>BGRA8 pixels of a crop only (BitmapTransform.Bounds): a very tall capture is never decoded whole.</summary>
    private static async Task<byte[]> CropAsync(BitmapDecoder decoder, int x, int y, int width, int height)
    {
        var transform = new BitmapTransform
        {
            Bounds = new BitmapBounds { X = (uint)x, Y = (uint)y, Width = (uint)width, Height = (uint)height },
        };
        PixelDataProvider data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        byte[] pixels = data.DetachPixelData();
        if (pixels.Length != width * height * 4)
            throw new InvalidOperationException($"the crop gave {pixels.Length} bytes, not {width * height * 4}");
        return pixels;
    }

    private static bool IsMagenta(byte[] bgra, int i) => bgra[i + 2] >= 200 && bgra[i + 1] <= 60 && bgra[i] >= 200;

    /// <summary>Scrolls the outer ScrollViewer to <paramref name="offset"/> (no animation) and waits for its final
    /// ViewChanged (none comes when it is there already).</summary>
    private static async Task ScrollToAsync(ScrollViewer scroller, double offset)
    {
        double target = Math.Clamp(offset, 0, scroller.ScrollableHeight);
        if (Math.Abs(scroller.VerticalOffset - target) < 0.01)
            return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
        {
            if (!e.IsIntermediate)
                done.TrySetResult();
        }

        scroller.ViewChanged += OnViewChanged;
        try
        {
            scroller.ChangeView(null, offset, null, disableAnimation: true);
            await WithTimeout(done.Task, ScrollLimit, $"the outer ScrollViewer at {offset:0.#}");
        }
        finally
        {
            scroller.ViewChanged -= OnViewChanged;
        }
    }

    private static bool Inside(Rect inner, Rect outer) =>
        inner.X >= outer.X && inner.Y >= outer.Y && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;

    private static double Offset(SlotPlacement p) => new[]
    {
        Math.Abs(p.Overlay.X - p.Slot.X), Math.Abs(p.Overlay.Y - p.Slot.Y),
        Math.Abs(p.Overlay.Width - p.Slot.Width), Math.Abs(p.Overlay.Height - p.Slot.Height),
    }.Max();

    private static double? MaxOffset(IReadOnlyList<SlotPlacement> placements) =>
        placements.Count == 0 ? null : placements.Max(Offset);

    private static bool IsQaLink(string url) => string.Equals(url, QaHtmlPages.QaLinkUrl, StringComparison.Ordinal);

    /// <summary>A host script's <c>{x, y, w, h}</c> result; null for anything else.</summary>
    private static Rect? ParseRect(string? json)
    {
        if (string.IsNullOrEmpty(json) || json == "null")
            return null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement e = document.RootElement;
            if (e.ValueKind != JsonValueKind.Object)
                return null;
            double x = e.GetProperty("x").GetDouble(), y = e.GetProperty("y").GetDouble();
            double w = e.GetProperty("w").GetDouble(), h = e.GetProperty("h").GetDouble();
            return w > 0 && h > 0 ? new Rect(x, y, w, h) : null;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException
                                          or FormatException)
        {
            return null;
        }
    }

    private static HostedHtmlCounters Delta(HostedHtmlCounters after, HostedHtmlCounters before) => new(
        after.RequestsSeen - before.RequestsSeen, after.DocumentsServed - before.DocumentsServed,
        after.RequestsDenied - before.RequestsDenied, after.NavigationsStarted - before.NavigationsStarted,
        after.NavigationsCancelled - before.NavigationsCancelled,
        after.FrameNavigationsCancelled - before.FrameNavigationsCancelled,
        after.NewWindowsCancelled - before.NewWindowsCancelled, after.LinksHandedOff - before.LinksHandedOff,
        after.WheelForwarded - before.WheelForwarded);

    private static double Ms(Stopwatch clock) => Math.Round(clock.Elapsed.TotalMilliseconds, 1);

    private static double? Round(double? value) => value is { } v && double.IsFinite(v) ? Math.Round(v, 2) : null;

    /// <summary>Waits for <paramref name="task"/> at most <paramref name="limit"/>; throws a TimeoutException naming
    /// <paramref name="what"/> after that.</summary>
    private static async Task WithTimeout(Task task, TimeSpan limit, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(limit)) != task)
            throw new TimeoutException($"{what}: not within {limit.TotalSeconds} s");
        await task;
    }

    private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan limit, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(limit)) != task)
            throw new TimeoutException($"{what}: not within {limit.TotalSeconds} s");
        return await task;
    }

    /// <summary>Runs one step; its failure goes to the errors and the run goes on.</summary>
    private async Task StepAsync(string name, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception error)
        {
            AddError(name, error);
        }
    }

    private void AddError(string step, Exception error) =>
        AddError(step, $"{error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}");

    private void AddError(string step, string message)
    {
        lock (_resultGate)
            _result.Errors.Add($"{step}: {message}");
    }

    /// <summary>Writes html-run.json as it is so far (<c>finished</c> false), unless the run finished. Off the UI
    /// thread.</summary>
    private void Checkpoint()
    {
        try
        {
            lock (_resultGate)
            {
                if (Volatile.Read(ref _finished) == 0)
                    Write();
            }
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"Histq: html-run.json checkpoint not written: {failure.GetType().Name}");
        }
    }

    /// <summary>Writes html-run.json (with <paramref name="error"/> when there is one) and exits with
    /// <paramref name="code"/>; only the first call does (any thread).</summary>
    private void Finish(string? error, int code)
    {
        if (Interlocked.Exchange(ref _finished, 1) == 1)
            return;
        try
        {
            lock (_resultGate)
            {
                if (error is not null)
                    _result.Errors.Add(error);
                _result.Ok = _result.Errors.Count == 0;
                _result.Finished = true;
                Write();
            }
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"Histq: html-run.json not written: {failure.GetType().Name}");
        }

        Environment.Exit(code);
    }

    /// <summary>Serializes the result; under <see cref="_resultGate"/>.</summary>
    private void Write()
    {
        _result.LastStep = _step;
        if (_result.Hostile is { LoopbackPort: not null } hostile && _hostileLoopback is { } loopback)
            RecordLoopback(hostile, loopback);
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "html-run.json"), JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
    }

    /// <summary>html-run.json. A field is null (left out) when its step did not get that far.</summary>
    private sealed class HtmlRunResult
    {
        public bool Ok { get; set; }

        /// <summary>False in a checkpoint (the run is still going, or the process died after it).</summary>
        public bool Finished { get; set; }
        public string? LastStep { get; set; }
        public string Mode { get; set; } = string.Empty;
        public List<string> Errors { get; } = [];
        public string? BuildConfig { get; set; }
        public string? WebViewRuntimeVersion { get; set; }
        public bool RecordOnly { get; set; }

        /// <summary>The WebView2 environment's additional browser arguments (empty with -HistqHtmlNoBrowserArgs).
        /// </summary>
        public string? BrowserArguments { get; set; }
        public double? RasterizationScale { get; set; }
        public double? Dpi { get; set; }

        /// <summary>The 2.5 MB page's WebView2: its greatest height (DIPs), how its document was shifted, and its
        /// re-anchors so far.</summary>
        public double? MaxViewDip { get; set; }
        public string? ShiftMethod { get; set; }
        public int? ReAnchors { get; set; }
        public double? DevicePixelRatio { get; set; }
        public string? ClientSize { get; set; }
        public double? WarmReadyMs { get; set; }
        public bool? TookOverWarmView { get; set; }
        public List<PageRecord> Pages { get; } = [];
        public WidthChangeRecord? WidthChange { get; set; }
        public ScrollRecord? Scroll { get; set; }
        public HostileRecord? Hostile { get; set; }
        public RevisitRecord? Revisit { get; set; }
        public EndRecord? End { get; set; }
        /// <summary>ok, timeout or not-run (auto mode, or the interactive step never got there).</summary>
        public string Wheel { get; set; } = "not-run";
        public string LinkClick { get; set; } = "not-run";
        public InteractiveRecord? Interactive { get; set; }

        /// <summary>The second interactive wheel, on the 2.5 MB page at 50,000 DIPs.</summary>
        public Wheel2Record? Wheel2 { get; set; }
        public DiagRecord? Diag { get; set; }
        public List<string>? RecordedUrls { get; set; }
        public int? Launched { get; set; }
    }

    private sealed class PageRecord
    {
        public string Key { get; set; } = string.Empty;
        public int HtmlBytes { get; set; }
        public int ExpectedSlots { get; set; }
        public bool TookOverWarm { get; set; }
        public double? ShowMs { get; set; }
        public double? LoadToMeasuredMs { get; set; }
        public double? ContentHeight { get; set; }
        public int? SlotCount { get; set; }
        public int? OverlaysPlaced { get; set; }
        public string? MeasureError { get; set; }
        public bool? RuntimeMissing { get; set; }
        public HostedHtmlCounters? Counters { get; set; }
    }

    private sealed class WidthChangeRecord
    {
        public double FromWidth { get; set; }
        public double? HeightBefore { get; set; }
        public double? ShrunkWidth { get; set; }
        public double? ShrinkMs { get; set; }
        public double? ShrunkHeight { get; set; }
        public double? BackWidth { get; set; }
        public double? BackMs { get; set; }
        public double? BackHeight { get; set; }
    }

    private sealed class ScrollRecord
    {
        public string? PageKey { get; set; }
        public double? ScrollableHeight { get; set; }
        public double? Offset { get; set; }
        public int? Placements { get; set; }
        public double? MaxOverlayOffset { get; set; }
        public string? PaintSlot { get; set; }
        public double? PaintOffsetPx { get; set; }
        public double? PaintOffsetEpx { get; set; }
        public PaintRecord? Paint { get; set; }

        /// <summary>The same slot's paint on screen (window capture) vs its overlay.</summary>
        public double? WindowPaintOffsetPx { get; set; }
        public double? WindowPaintOffsetEpx { get; set; }
        public double? WindowPaintWaitMs { get; set; }
        public bool? WindowSettled { get; set; }
        public double? WindowSettleMs { get; set; }
        public double? WindowFirstOffsetEpx { get; set; }
        public string? WindowCaptureError { get; set; }
        public WindowPaintRecord? Window { get; set; }

        /// <summary>The 2.5 MB page at 50,000 DIPs after a re-anchor.</summary>
        public ReanchorRecord? Reanchor { get; set; }
    }

    private sealed class ReanchorRecord
    {
        public double? Offset { get; set; }
        public double? AnchorWaitMs { get; set; }
        public string? AnchorError { get; set; }
        public int? ReAnchors { get; set; }
        public string? ShiftMethod { get; set; }
        public double? AnchorTop { get; set; }
        public double? DocShift { get; set; }
        public double? LastReAnchorMs { get; set; }
        public string? Slot { get; set; }
        public double? OverlayOffset { get; set; }
        public string? CaptureError { get; set; }
        public double? PaintOffsetPx { get; set; }
        public double? PaintOffsetEpx { get; set; }
        public double? PaintWaitMs { get; set; }
        public bool? Settled { get; set; }
        public double? SettleMs { get; set; }
        public double? FirstOffsetEpx { get; set; }
        public WindowPaintRecord? Window { get; set; }
    }

    private sealed class WindowPaintRecord
    {
        public string? Error { get; set; }

        /// <summary>Frames captured, whether the target painted in the last one, the ms until it first did, whether
        /// 3 painted frames in a row over at least 300 ms then agreed (settled) and the ms from the first painted frame
        /// to that, and the first painted frame's slot offset (the graded one is the settled frame's).</summary>
        public int? Attempts { get; set; }
        public bool? Painted { get; set; }
        public double? PaintWaitMs { get; set; }
        public bool? Settled { get; set; }
        public double? SettleMs { get; set; }
        public double? FirstOffsetPx { get; set; }
        public double? FirstOffsetEpx { get; set; }
        public string? FirstExpectedPx { get; set; }
        public string? FirstPaintedPx { get; set; }

        /// <summary>Every frame captured: its ms, whether it painted, the slot's green box and its offset (px).</summary>
        public List<string> Frames { get; } = [];
        public string? ViewportCenterColor { get; set; }
        public string? SlotCenterColor { get; set; }
        public string? ComparedTo { get; set; }
        public double? CaptureMs { get; set; }
        public string? CaptureSize { get; set; }
        public string? FrameBounds { get; set; }
        public string? WindowRect { get; set; }
        public string? ClientOrigin { get; set; }
        public string? Origin { get; set; }
        public string? ClientOffset { get; set; }
        public double? Scale { get; set; }
        public string? PngFile { get; set; }
        public string? ShownPngFile { get; set; }
        public string? ShownError { get; set; }
        public string? ExpectedPx { get; set; }
        public string? PaintedPx { get; set; }
        public double? SlotTopOffsetPx { get; set; }
        public double? SlotOffsetPx { get; set; }
        public double? SlotOffsetEpx { get; set; }
        public string? BandCenterPx { get; set; }
        public int? BandSamples { get; set; }
        public int? BandMagentaSamples { get; set; }
        public bool? BandPainted { get; set; }
        public string? BandColor { get; set; }
    }

    private sealed class PaintRecord
    {
        public double ViewWidth { get; set; }
        public double ViewHeight { get; set; }
        public double? CaptureMs { get; set; }
        public string? CaptureError { get; set; }
        public long? PngBytes { get; set; }
        public string? PngFile { get; set; }
        public int? PngWidth { get; set; }
        public int? PngHeight { get; set; }
        public double? CaptureScaleX { get; set; }
        public double? CaptureScaleY { get; set; }
        public double? PaintWaitMs { get; set; }
        public string? ComparedTo { get; set; }
        public string? ExpectedPx { get; set; }
        public string? PaintedPx { get; set; }
        public double? OffsetPx { get; set; }
        public double? OffsetEpx { get; set; }
        public string? BandCenterPx { get; set; }
        public bool? BandPainted { get; set; }
        public string? BandColor { get; set; }
        public int? BandMagentaPixels { get; set; }
    }

    private sealed class HostileRecord
    {
        public int? PageScriptRuns { get; set; }
        public bool? HostScriptOk { get; set; }
        public double? RefreshWaitMs { get; set; }

        /// <summary>The loopback listener's port and the connections it accepted over the whole run (refreshed at every
        /// write); null when it could not listen.</summary>
        public int? LoopbackPort { get; set; }
        public int? LoopbackConnections { get; set; }

        /// <summary>Each connection's ms (from the listener's start, right before the hostile page loaded) and request
        /// line (INFO for the grader).</summary>
        public List<LoopbackHit>? LoopbackRequests { get; set; }

        /// <summary>The requests that got past the view: <see cref="LoopbackConnections"/>.</summary>
        public int? OutboundRequests { get; set; }

        /// <summary>The page's base URL and its relative link still on <see cref="HostedHtmlView.PageUrl"/>.</summary>
        public bool? BaseUriKept { get; set; }
        public HostedHtmlCounters? Counters { get; set; }
    }

    private sealed class RevisitRecord
    {
        public string? PageKey { get; set; }
        public int ParkedBefore { get; set; }
        public bool Swapped { get; set; }
        public double? RevisitMs { get; set; }
    }

    private sealed class EndRecord
    {
        public double? BandY { get; set; }
        public double? BandHeight { get; set; }
        public double? Offset { get; set; }
        public double? ScrollableHeight { get; set; }
        public double? AnchorWaitMs { get; set; }
        public double? AnchorTop { get; set; }
        public double? DocShift { get; set; }
        public int? Placements { get; set; }
        public double? MaxOverlayOffset { get; set; }
        public string? LastSlot { get; set; }
        public double? LastOverlayOffset { get; set; }
        public double? LastSlotGapToBand { get; set; }

        /// <summary>The window capture's error; the fields below come from it.</summary>
        public string? CaptureError { get; set; }
        public bool? LastBlockPainted { get; set; }
        public string? SampledColor { get; set; }
        public double? LastSlotPaintOffsetPx { get; set; }
        public double? LastSlotPaintOffsetEpx { get; set; }
        public double? PaintWaitMs { get; set; }
        public bool? Settled { get; set; }
        public double? SettleMs { get; set; }
        public double? FirstOffsetEpx { get; set; }
        public WindowPaintRecord? Window { get; set; }

        /// <summary>Info only: CapturePreviewAsync of the page.</summary>
        public string? PreviewPngSize { get; set; }
        public string? PreviewError { get; set; }
        public string? PreviewBandColor { get; set; }
    }

    /// <summary>The diagnostics after gate (f); the sweep is graded with (f), the rest is not.</summary>
    private sealed class DiagRecord
    {
        public List<SweepRecord> Sweep { get; } = [];
        public string? SweepError { get; set; }
        public double? MaxTextureHint { get; set; }
        public List<FarRecord> Far { get; } = [];
        public HostScrollRecord? HostScroll { get; set; }

        /// <summary>One page per hostile element kind and a control, each with its own loopback listener.</summary>
        public List<LeakRecord> Leak { get; } = [];
    }

    private sealed class LeakRecord
    {
        public string Kind { get; set; } = string.Empty;
        public int? Port { get; set; }
        public int? Connections { get; set; }
        public List<string>? RequestLines { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>One connection to a <see cref="LoopbackListener"/>: when (ms from the listener's start) and its first
    /// line (the request line, e.g. <c>GET /x.png HTTP/1.1</c>; <c>(no data)</c> for a bare preconnect, nothing after
    /// the line kept).</summary>
    private sealed class LoopbackHit
    {
        public double Ms { get; set; }
        public string FirstBytes { get; set; } = Reading;

        /// <summary>The request line before the read ended.</summary>
        public const string Reading = "(reading)";
    }

    /// <summary>A listener on 127.0.0.1 (a port the system picks), never stopped before the process exits: counts every
    /// connection it accepts and reads its request line (at most <see cref="FirstBytesMax"/> bytes, for at most
    /// <see cref="ReadLimit"/>). A failure of the accept loop (later connections uncounted) is reported.</summary>
    private sealed class LoopbackListener
    {
        private const int FirstBytesMax = 200;
        private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(1);

        private readonly object _gate = new();
        private readonly List<LoopbackHit> _hits = [];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Action<string> _failed;
        private int _connections;

        private LoopbackListener(int port, Action<string> failed)
        {
            Port = port;
            _failed = failed;
        }

        public int Port { get; }

        public int Connections => Volatile.Read(ref _connections);

        /// <summary>A copy of the connections so far, oldest first.</summary>
        public List<LoopbackHit> Hits
        {
            get
            {
                lock (_gate)
                    return [.. _hits.Select(h => new LoopbackHit { Ms = h.Ms, FirstBytes = h.FirstBytes })];
            }
        }

        public bool Reading
        {
            get
            {
                lock (_gate)
                    return _hits.Any(h => h.FirstBytes == LoopbackHit.Reading);
            }
        }

        public static LoopbackListener Start(Action<string> failed)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var loopback = new LoopbackListener(((IPEndPoint)listener.LocalEndpoint).Port, failed);
            _ = Task.Run(() => loopback.AcceptAsync(listener));
            return loopback;
        }

        private async Task AcceptAsync(TcpListener listener)
        {
            try
            {
                while (true)
                {
                    TcpClient client = await listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref _connections);
                    var hit = new LoopbackHit { Ms = Ms(_clock) };
                    lock (_gate)
                        _hits.Add(hit);
                    _ = Task.Run(() => ReadAsync(client, hit));
                }
            }
            catch (Exception error)
            {
                _failed($"accept: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}");
            }
        }

        private async Task ReadAsync(TcpClient client, LoopbackHit hit)
        {
            var buffer = new byte[FirstBytesMax];
            int length = 0;
            string? failure = null;
            using (client)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(ReadLimit);
                    NetworkStream stream = client.GetStream();
                    while (length < buffer.Length && Array.IndexOf(buffer, (byte)'\n', 0, length) < 0)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token);
                        if (read == 0)
                            break;
                        length += read;
                    }
                }
                catch (OperationCanceledException)
                {
                    // The read limit: what came so far.
                }
                catch (Exception error)
                {
                    failure = $"(read failed: {error.GetType().Name})";
                }
            }

            string line = length == 0 ? failure ?? "(no data)" : RequestLine(buffer.AsSpan(0, length));
            lock (_gate)
                hit.FirstBytes = line;
        }

        /// <summary>The bytes up to the first line break, printable ASCII only (anything else as <c>?</c>).</summary>
        private static string RequestLine(ReadOnlySpan<byte> bytes)
        {
            int end = bytes.IndexOfAny((byte)'\r', (byte)'\n');
            ReadOnlySpan<byte> line = end < 0 ? bytes : bytes[..end];
            var text = new StringBuilder(line.Length);
            foreach (byte b in line)
                text.Append(b is >= 0x20 and < 0x7f ? (char)b : '?');
            return text.ToString();
        }
    }

    private sealed class SweepRecord
    {
        public double? Wanted { get; set; }
        public bool End { get; set; }
        public double? Offset { get; set; }
        public double? AnchorWaitMs { get; set; }
        public double? AnchorTop { get; set; }
        public double? DocShift { get; set; }
        public string? Slot { get; set; }
        public bool? Painted { get; set; }
        public double? PaintWaitMs { get; set; }
        public bool? Settled { get; set; }
        public double? SettleMs { get; set; }
        public double? FirstOffsetEpx { get; set; }
        public double? SlotPaintOffsetEpx { get; set; }

        /// <summary>The window capture behind this row: expected and painted boxes, first and last, every frame.</summary>
        public WindowPaintRecord? Window { get; set; }
        public string? ViewportCenterColor { get; set; }
        public string? Error { get; set; }
    }

    private sealed class FarRecord
    {
        public double Spacer { get; set; }
        public double? LayerTop { get; set; }
        public double? Offset { get; set; }
        public string? Slot { get; set; }
        public bool? FarPainted { get; set; }
        public double? FarPaintOffsetEpx { get; set; }
        public double? PaintWaitMs { get; set; }
        public string? ViewportCenterColor { get; set; }
        public string? Error { get; set; }
    }

    private sealed class HostScrollRecord
    {
        public double? ScrollToY { get; set; }
        public double? ScrollToMoved { get; set; }
        public double? ScrollTopY { get; set; }
        public double? ScrollTopMoved { get; set; }
        public double? ResetY { get; set; }
        public double? AnchorTop { get; set; }
        public string? ShiftMethod { get; set; }
        public double? WantedY { get; set; }
        public string? Error { get; set; }
    }

    private sealed class InteractiveRecord
    {
        public string? ClientBox { get; set; }
        public string? ScreenBox { get; set; }
        public double? OffsetBefore { get; set; }
        public double? OffsetAfter { get; set; }
        public double? WaitMs { get; set; }
        public int? WheelForwarded { get; set; }
        public int? LinksHandedOff { get; set; }
        public int? QaLinkRecorded { get; set; }
    }

    private sealed class Wheel2Record
    {
        /// <summary>ok or timeout (not-run until the wait ended).</summary>
        public string Result { get; set; } = "not-run";
        public double? AnchorWaitMs { get; set; }
        public string? ClientBox { get; set; }
        public string? ScreenBox { get; set; }
        public double? OffsetBefore { get; set; }
        public double? OffsetAfter { get; set; }
        public double? WaitMs { get; set; }
        public int? WheelForwarded { get; set; }
        public int? ReAnchors { get; set; }
        public double? AnchorTop { get; set; }
    }
}
#endif
