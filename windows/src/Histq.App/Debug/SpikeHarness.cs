#if HISTQ_QA
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Runtime;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Histq.App.Diff;
using Histq.App.Graph;
using Histq.Core;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Histq.App;

public partial class App
{
    /// <summary>The front window once <see cref="OnLaunched"/> has opened the windows (QA builds, for <see cref="SpikeHarness"/>).</summary>
    internal MainWindow? QaMainWindow => _windows?.Windows.FirstOrDefault();
}

/// <summary>
/// The phase 5 spike harness (QA builds only). Launch flags: <c>-HistqStateDir &lt;dir&gt;</c>,
/// <c>-HistqWindowSize W,H</c> (the client size in physical pixels), <c>-HistqSpikeLog &lt;dump&gt;</c> (a
/// NUL-terminated log in <see cref="LogReader.Arguments"/>' format, made by windows/scripts/qa-data.sh dump) and
/// <c>-HistqScrollProbe &lt;seconds&gt;</c> (default 10) and <c>-HistqScrollPacing draw|rendering</c> (default draw,
/// see <see cref="ScrollProbeAsync"/>), and <c>-HistqSubjectText draw|off</c> (default draw; off leaves the rows'
/// subjects undrawn, to measure the graph without text). Without <c>-HistqSpikeLog</c>, <c>-HistqScrollProbe</c> is the
/// repo tab's scroll probe instead (QaFlags' <c>QaRepoProbes</c>, through <see cref="RepoScrollProbeAsync"/>), and
/// <c>-HistqDiffScrollProbe</c> the same probe on an open file's diff (<see cref="DiffScrollProbeAsync"/>): the probe
/// scrolls a <see cref="ScrollProbeTarget"/>, the graph's canvas or the diff's.
/// <para>
/// GC diagnostics of the scroll probe: <c>-HistqGcLatency Batch|Interactive|LowLatency|SustainedLowLatency</c> (default:
/// the runtime's mode, untouched) is set right before the probe and restored after it; <c>-HistqProbeDelay
/// &lt;seconds&gt;</c> (default 0) waits that long after the load and the first rows drawn before the probe starts. The
/// probe records <see cref="GC.GetGCMemoryInfo(GCKind)"/> per kind before and after it, the runtime's GC events
/// (<see cref="GcEventListener"/>) while it runs, and the bytes the process allocated over it
/// (<see cref="GC.GetTotalAllocatedBytes"/>, every thread).
/// </para>
/// <para>
/// Bisect switches of the scroll probe: <c>-HistqBisect &lt;comma list&gt;</c> of <c>noSheetLayoutHook</c> (the main
/// window's RootGrid.LayoutUpdated stops rebuilding the joined sheet) and <c>noAutomation</c> (the graph's automation
/// peer creates no row peers and reports no children). Each is on during the scroll probe only. The probe also counts
/// the layout passes, sheet rebuilds, TransformToVisual calls and automation children requests (and row peers made)
/// over its run.
/// </para>
/// <para>
/// Without <c>-HistqSpikeLog</c> it only sizes the window, which stays open for the interactive title-bar checks. With
/// it, the dump is parsed and laid out off the UI thread in pages, each page handed to the graph on the UI thread; then
/// the scroll, precision and click probes run, <c>&lt;stateDir&gt;\Probes\spike.json</c> is written and the process
/// exits 0, or non-zero with the error in spike.json.
/// </para>
/// <para>
/// With <c>-HistqScrollProbe 0</c> as well, the dump loads the same way, but no probe runs: spike.json gets the load
/// fields and <c>"probes": "skipped"</c>, and the app stays open (no watchdog) for the interactive real-input checks.
/// </para>
/// </summary>
internal sealed class SpikeHarness
{
    private const string WindowSizeFlag = "-HistqWindowSize";
    private const string SpikeLogFlag = "-HistqSpikeLog";
    private const string ScrollProbeFlag = "-HistqScrollProbe";
    private const string ScrollPacingFlag = "-HistqScrollPacing";
    private const string GcLatencyFlag = "-HistqGcLatency";
    private const string ProbeDelayFlag = "-HistqProbeDelay";
    private const string SubjectTextFlag = "-HistqSubjectText";
    private const string BisectFlag = "-HistqBisect";

    private const string NoSheetLayoutHook = "noSheetLayoutHook";
    private const string NoAutomation = "noAutomation";

    private const int FirstPageSize = LogReader.DefaultPageSize;
    private const int PageSize = 20_000;

    /// <summary>The programmatic scroll speed of the scroll probe.</summary>
    private const double RowsPerSecond = 2000;

    /// <summary>Wheel notches the scroll probe sends, spread over its duration; one notch scrolls 3 rows.</summary>
    private const int WheelSteps = 200;

    private const double WheelRows = 3;

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DrawWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(25);

    /// <summary>The fallback timer of the draw-paced scroll probe.</summary>
    private static readonly TimeSpan PacingTimerInterval = TimeSpan.FromMilliseconds(16);

    /// <summary>The draw-paced scroll probe counts as starved (the timer steps) after this long without a step.</summary>
    private const double PacingStarvedMs = 50;

    /// <summary>
    /// The wait after the scroll probe before the GC event listener is disposed: the runtime hands events to it on a
    /// dispatch thread, a little after they happen.
    /// </summary>
    private static readonly TimeSpan GcEventsDrain = TimeSpan.FromMilliseconds(500);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly LaunchFlags _flags;
    private readonly string _probePath;
    /// <summary>The process's age when the harness was made; <see cref="_clock"/> runs from then.</summary>
    private readonly TimeSpan _startAge;
    private readonly Stopwatch _clock;
    private readonly SpikeResult _result = new();
    private readonly Lock _writeLock = new();

    private GraphCanvas? _canvas;
    private GraphDrawInfo? _lastDraw;

    /// <summary>The wall-clock time of the scroll probe's start (its <c>clock</c>'s zero), for the GC event times.</summary>
    private DateTime _probeStartUtc;

    private SpikeHarness(IReadOnlyList<string> arguments)
    {
        _flags = new LaunchFlags(arguments);
        StatePaths paths = StatePaths.Resolve(arguments, Environment.GetEnvironmentVariable);
        _probePath = Path.Combine(paths.Root, "Probes", "spike.json");
        // One wall-clock reading: a clock step during the run (a VM syncing its time) cannot skew the timings.
        using var process = Process.GetCurrentProcess();
        _startAge = DateTime.Now - process.StartTime;
        _clock = Stopwatch.StartNew();
    }

    /// <summary>
    /// Starts the harness; call on the UI thread right after the <see cref="App"/> is made. The dump starts loading at
    /// once; everything else waits for the main window.
    /// </summary>
    public static void Start(IReadOnlyList<string> arguments)
    {
        var harness = new SpikeHarness(arguments);
        string? log = harness._flags.String(SpikeLogFlag);
        ChannelReader<Page>? pages = null;
        if (!string.IsNullOrEmpty(log))
        {
            pages = Load(log);
            Application.Current.UnhandledException += (_, e) => harness.Fail(e.Exception.ToString(), 1);
        }

        _ = harness.RunAsync(pages);
    }

    /// <summary>
    /// Never throws. With a dump, any failure is written to spike.json and exits the process; without one, a failure
    /// (the window size not applied) is ignored and the app stays up.
    /// </summary>
    private async Task RunAsync(ChannelReader<Page>? pages)
    {
        try
        {
            double scrollSeconds = _flags.Double(ScrollProbeFlag) ?? 10;
            bool interactive = scrollSeconds == 0;
            if (pages is not null && !interactive)
            {
                _ = Task.Delay(Watchdog).ContinueWith(
                    _ => Fail($"watchdog: the spike did not finish in {Watchdog.TotalMinutes} minutes", 3),
                    TaskScheduler.Default);
            }

            MainWindow window = await WaitForAsync(() => (Application.Current as App)?.QaMainWindow, "the main window");
            if (_flags.Size(WindowSizeFlag) is var (width, height))
                window.AppWindow.ResizeClient(new SizeInt32(width, height));
            if (pages is null)
                return;
            bool drawPacing = _flags.String(ScrollPacingFlag) switch
            {
                null or "draw" => true,
                "rendering" => false,
                var other => throw new ArgumentException($"{ScrollPacingFlag} must be rendering or draw, not '{other}'"),
            };
            // An explicit list: Enum.TryParse would also take NoGCRegion and numbers.
            GCLatencyMode? gcLatency = _flags.String(GcLatencyFlag) switch
            {
                null => null,
                "Batch" => GCLatencyMode.Batch,
                "Interactive" => GCLatencyMode.Interactive,
                "LowLatency" => GCLatencyMode.LowLatency,
                "SustainedLowLatency" => GCLatencyMode.SustainedLowLatency,
                var other => throw new ArgumentException(
                    $"{GcLatencyFlag} must be Batch, Interactive, LowLatency or SustainedLowLatency, not '{other}'"),
            };
            bool drawSubjects = _flags.String(SubjectTextFlag) switch
            {
                null or "draw" => true,
                "off" => false,
                var other => throw new ArgumentException($"{SubjectTextFlag} must be draw or off, not '{other}'"),
            };
            double probeDelay = 0;
            if (_flags.String(ProbeDelayFlag) is { } delayText)
            {
                probeDelay = _flags.Double(ProbeDelayFlag) is >= 0 and var delay
                    ? delay
                    : throw new ArgumentException($"{ProbeDelayFlag} must be a number of seconds >= 0, not '{delayText}'");
            }

            string[] bisect = ParseBisect(_flags.String(BisectFlag));
            _result.Bisect = bisect;

            _canvas = window.GraphCanvas;
            _canvas.DrawSubjects = drawSubjects;
            _result.SubjectText = drawSubjects ? "draw" : "off";
            _canvas.DrawCompleted += OnDrawCompleted;
            await LoadRowsAsync(pages);
            await WaitForAsync(
                () => _result.FirstRowsMs is not null && _canvas.ViewportHeight > 0 ? _canvas : null,
                "the first rows drawn");
            SizeInt32 client = window.AppWindow.ClientSize;
            _result.ClientSize = $"{client.Width},{client.Height}";
            _result.RowHeight = _canvas.RowHeight;
            _result.ViewportHeight = _canvas.ViewportHeight;
            _result.GcLatencyMode = GCSettings.LatencyMode.ToString();
            _result.GcConcurrent = AppContext.TryGetSwitch("System.GC.Concurrent", out bool concurrent) ? concurrent : null;
            _result.GcServer = GCSettings.IsServerGC;

            if (interactive)
            {
                _result.Probes = "skipped";
                Write();
                return;
            }

            if (probeDelay > 0)
                await Task.Delay(TimeSpan.FromSeconds(probeDelay));
            _result.ProbeDelaySeconds = probeDelay;

            GCLatencyMode latencyBefore = GCSettings.LatencyMode;
            if (gcLatency is { } mode)
                GCSettings.LatencyMode = mode;
            _result.GcLatencyModeDuringProbe = GCSettings.LatencyMode.ToString();
            GcEventListener? gcEvents = StartGcEvents();
            SetBisect(window, bisect, on: true);
            try
            {
                await ScrollProbeAsync(window, new GraphScrollTarget(_canvas), scrollSeconds, drawPacing);
            }
            finally
            {
                SetBisect(window, bisect, on: false);
                if (gcLatency is not null)
                    GCSettings.LatencyMode = latencyBefore;
                await StopGcEventsAsync(gcEvents);
            }

            await PrecisionProbeAsync();
            await ClickProbeAsync();
            _result.Backdrop = window.SystemBackdrop switch
            {
                MicaBackdrop => "mica",
                DesktopAcrylicBackdrop => "acrylic",
                _ => "none",
            };
            _result.MicaSupported = MicaController.IsSupported();

            Write();
            Environment.Exit(0);
        }
        catch (Exception e) when (pages is not null)
        {
            Fail(e.ToString(), 1);
        }
        catch (Exception e)
        {
            Debug.WriteLine($"SpikeHarness: {e}");
        }
    }

    /// <summary>Writes spike.json with <paramref name="error"/> and exits with <paramref name="code"/>.</summary>
    private void Fail(string error, int code)
    {
        _result.Error = error;
        try
        {
            Write();
        }
        finally
        {
            Environment.Exit(code);
        }
    }

    private void Write()
    {
        lock (_writeLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_probePath)!);
            File.WriteAllText(_probePath, JsonSerializer.Serialize(_result, JsonOptions));
        }
    }

    /// <summary>The <see cref="BisectFlag"/> values (none without the flag); throws on an unknown or empty list.</summary>
    private static string[] ParseBisect(string? text)
    {
        if (text is null)
            return [];
        string[] values = text
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string? unknown = values.FirstOrDefault(v => v is not (NoSheetLayoutHook or NoAutomation));
        if (values.Length == 0 || unknown is not null)
        {
            throw new ArgumentException(
                $"{BisectFlag} must be a comma list of {NoSheetLayoutHook} and {NoAutomation}, not '{text}'");
        }

        return values;
    }

    /// <summary>Turns the <paramref name="bisect"/> switches on or off.</summary>
    private static void SetBisect(MainWindow window, string[] bisect, bool on)
    {
        GraphCanvas canvas = window.GraphCanvas;
        if (bisect.Contains(NoSheetLayoutHook))
            window.QaNoSheetLayoutHook = on;
        if (bisect.Contains(NoAutomation))
            canvas.QaNoAutomation = on;
    }

    /// <summary>Zeroes the window's and the scrolled canvas's QA counters (the scroll probe's start).</summary>
    private static void ResetCounters(MainWindow window, ScrollProbeTarget target)
    {
        window.QaLayoutUpdatedCount = 0;
        window.QaSheetUpdateCount = 0;
        window.QaTransformToVisualCount = 0;
        target.ResetCounters();
    }

    /// <summary>Records the window's and the scrolled canvas's QA counters (the scroll probe's end).</summary>
    private void ReadCounters(MainWindow window, ScrollProbeTarget target)
    {
        _result.LayoutUpdatedCount = window.QaLayoutUpdatedCount;
        _result.SheetUpdateCount = window.QaSheetUpdateCount;
        _result.TransformToVisualCount = window.QaTransformToVisualCount;
        (_result.AutomationEventsCount, _result.AutomationRowPeersCreated) = target.Counters;
    }

    /// <summary>
    /// The scroll probe (<see cref="ScrollProbeAsync"/>, the same steps, pacing and measures) on a repo tab's graph
    /// (QaFlags' <c>-HistqScrollProbe</c> without a dump): spike.json's fields as JSON, for <c>qa-data.sh check-scroll</c>.
    /// <c>parsedCommits</c> is the graph's row count. Throws when the probe times out.
    /// </summary>
    internal static async Task<string> RepoScrollProbeAsync(
        MainWindow window, GraphCanvas canvas, double seconds, bool drawPacing)
    {
        var harness = new SpikeHarness([]) { _canvas = canvas };
        harness._result.ParsedCommits = canvas.RowCount;
        harness._result.RowHeight = canvas.RowHeight;
        harness._result.ViewportHeight = canvas.ViewportHeight;
        harness._result.GcLatencyMode = GCSettings.LatencyMode.ToString();
        harness._result.GcServer = GCSettings.IsServerGC;
        await harness.ScrollProbeAsync(window, new GraphScrollTarget(canvas), seconds, drawPacing);
        return JsonSerializer.Serialize(harness._result, JsonOptions);
    }

    /// <summary>
    /// The same scroll probe on an open file's diff (QaFlags' <c>-HistqDiffScrollProbe</c>): spike.json's fields as
    /// JSON, for <c>qa-data.sh check-scroll</c>, with <c>parsedCommits</c> the diff's row count and <c>rowHeight</c> its
    /// line height (2000 lines a second, 200 wheel notches of 3 lines). Throws when the probe times out.
    /// </summary>
    internal static async Task<string> DiffScrollProbeAsync(
        MainWindow window, DiffTableCanvas canvas, double seconds, bool drawPacing)
    {
        var harness = new SpikeHarness([]);
        harness._result.ParsedCommits = canvas.RowCount;
        harness._result.RowHeight = canvas.LineHeight;
        harness._result.ViewportHeight = canvas.ViewportHeight;
        harness._result.GcLatencyMode = GCSettings.LatencyMode.ToString();
        harness._result.GcServer = GCSettings.IsServerGC;
        await harness.ScrollProbeAsync(window, new DiffScrollTarget(canvas), seconds, drawPacing);
        return JsonSerializer.Serialize(harness._result, JsonOptions);
    }

    private double SinceLaunchMs() => (_startAge + _clock.Elapsed).TotalMilliseconds;

    private void OnDrawCompleted(object? sender, GraphDrawInfo info)
    {
        _lastDraw = info;
        if (_result.FirstRowsMs is null && info.FirstRow >= 0)
            _result.FirstRowsMs = SinceLaunchMs();
    }

    // ---- Load ----

    /// <summary>A laid-out page: <see cref="Rows"/>[i] is the row of <see cref="Commits"/>[i].</summary>
    private sealed record Page(GraphRow[] Rows, List<Commit> Commits);

    /// <summary>Parses the dump on one thread and lays it out on another; the pages come out in order.</summary>
    private static ChannelReader<Page> Load(string path)
    {
        var parsed = Channel.CreateUnbounded<List<Commit>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var laidOut = Channel.CreateUnbounded<Page>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        _ = Task.Run(() => Parse(path, parsed.Writer));
        _ = Task.Run(() => LayOutAsync(parsed.Reader, laidOut.Writer));
        return laidOut.Reader;
    }

    /// <summary>Reads NUL-terminated records (a last one without NUL too) and parses them in pages.</summary>
    private static void Parse(string path, ChannelWriter<List<Commit>> output)
    {
        try
        {
            using var reader = new StreamReader(
                path,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                detectEncodingFromByteOrderMarks: false,
                new FileStreamOptions { BufferSize = 1 << 16, Options = FileOptions.SequentialScan });
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            // A small first page, so the first rows show early.
            int pageSize = FirstPageSize;
            var page = new List<Commit>(pageSize);
            var buffer = new char[1 << 20];
            int end = 0;

            void Add(ReadOnlySpan<char> record)
            {
                if (LogParser.Parse(record, names) is not { } commit)
                    return;
                page.Add(commit);
                if (page.Count >= pageSize)
                {
                    output.TryWrite(page);
                    pageSize = PageSize;
                    page = new List<Commit>(pageSize);
                }
            }

            while (true)
            {
                // A record longer than the buffer (a huge message) grows it.
                if (end == buffer.Length)
                    Array.Resize(ref buffer, buffer.Length * 2);
                int read = reader.Read(buffer, end, buffer.Length - end);
                if (read == 0)
                {
                    Add(buffer.AsSpan(0, end));
                    break;
                }

                int start = 0;
                int scan = end;
                end += read;
                int nul;
                while ((nul = buffer.AsSpan(scan, end - scan).IndexOf('\0')) >= 0)
                {
                    nul += scan;
                    Add(buffer.AsSpan(start, nul - start));
                    start = scan = nul + 1;
                }

                Array.Copy(buffer, start, buffer, 0, end - start);
                end -= start;
            }

            if (page.Count > 0)
                output.TryWrite(page);
            output.TryComplete();
        }
        catch (Exception e)
        {
            output.TryComplete(e);
        }
    }

    private static async Task LayOutAsync(ChannelReader<List<Commit>> input, ChannelWriter<Page> output)
    {
        try
        {
            var layout = new GraphLayout();
            await foreach (List<Commit> commits in input.ReadAllAsync().ConfigureAwait(false))
                output.TryWrite(new Page(layout.Append(commits), commits));
            output.TryComplete();
        }
        catch (Exception e)
        {
            output.TryComplete(e);
        }
    }

    /// <summary>Hands every page to the graph on the UI thread as it comes (the canvas lists change only here).</summary>
    private async Task LoadRowsAsync(ChannelReader<Page> pages)
    {
        var rows = new List<GraphRow>();
        var commits = new List<Commit>();
        await foreach (Page page in pages.ReadAllAsync())
        {
            rows.AddRange(page.Rows);
            commits.AddRange(page.Commits);
            _canvas!.SetRows(rows, commits);
        }

        _result.FullLoadMs = SinceLaunchMs();
        _result.ParsedCommits = commits.Count;
    }

    // ---- Probes ----

    /// <summary>
    /// For <paramref name="seconds"/>: the view scrolls at <see cref="RowsPerSecond"/>, and <see cref="WheelSteps"/>
    /// wheel-notch steps are spread over the run; the direction turns at either end. Records the frame intervals
    /// (RenderingTime deltas), the canvas's draw times and draw cadence, and the GCs over the run.
    /// <para>
    /// Pacing: with <paramref name="drawPacing"/> false (<c>rendering</c>), each step is applied inside the
    /// CompositionTarget.Rendering handler, its distance from the RenderingTime delta. With it true (<c>draw</c>), each
    /// step is queued on the dispatcher by DrawCompleted, so it runs right after the previous draw, its distance from the
    /// wall-clock time since the previous step; a <see cref="PacingTimerInterval"/> timer applies the first step, and a
    /// step whenever none was applied for <see cref="PacingStarvedMs"/> (a step that changed nothing, so no draw
    /// followed). Rendering only measures then, and sends the wheel steps still due when the run ends.
    /// </para>
    /// <para>
    /// The interval stats leave out the first interval (<c>firstIntervalMs</c>): it can reach back before the probe.
    /// An interval's index is the index of the Rendering tick that closed it (tick 0 is the probe's first), so the first
    /// interval is index 1; <c>…AtMs</c> times are wall-clock ms since the probe subscribed. The first interval includes
    /// setup time when it is longer than the wall-clock time from the subscription to the tick that closed it.
    /// </para>
    /// </summary>
    private async Task ScrollProbeAsync(MainWindow window, ScrollProbeTarget canvas, double seconds, bool drawPacing)
    {
        DispatcherQueue dispatcher = canvas.Dispatcher;
        double rh = canvas.RowHeight;
        // Sized up front, so the probe allocates nothing per frame while it measures the GCs.
        int capacity = (int)Math.Ceiling(seconds * 250) + 64;
        var intervals = new List<double>(capacity);
        var intervalAt = new List<double>(capacity);
        var draws = new List<double>(capacity);
        var drawAt = new List<double>(capacity);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Stopwatch();
        TimeSpan? first = null;
        TimeSpan? previous = null;
        double? firstTickAt = null;
        double? secondTickAt = null;
        double renderElapsed = 0;
        int wheelSent = 0;
        double direction = 1;
        bool finished = false;
        bool stepQueued = false;
        double lastStepAt = 0;
        int drawSteps = 0;
        int timerSteps = 0;

        void Step(double dt, double elapsed)
        {
            if (canvas.AtEnd && direction > 0)
                direction = -1;
            else if (canvas.AtTop && direction < 0)
                direction = 1;

            canvas.ScrollByPixels(direction * RowsPerSecond * dt * rh);
            int due = elapsed >= seconds ? WheelSteps : (int)Math.Min(WheelSteps, Math.Floor(WheelSteps * elapsed / seconds));
            for (; wheelSent < due; wheelSent++)
                canvas.ScrollByPixels(direction * WheelRows * rh);
        }

        void PacedStep(bool fromTimer)
        {
            if (finished)
                return;
            double now = clock.Elapsed.TotalMilliseconds;
            Step((now - lastStepAt) / 1000, renderElapsed);
            lastStepAt = now;
            if (fromTimer)
                timerSteps++;
            else
                drawSteps++;
        }

        void OnQueuedStep()
        {
            stepQueued = false;
            try
            {
                PacedStep(fromTimer: false);
            }
            catch (Exception exception)
            {
                done.TrySetException(exception);
            }
        }

        DispatcherQueueHandler queuedStep = OnQueuedStep;

        void OnDraw(double drawMs)
        {
            draws.Add(drawMs);
            drawAt.Add(clock.Elapsed.TotalMilliseconds);
            if (drawPacing && !finished && !stepQueued)
                stepQueued = dispatcher.TryEnqueue(queuedStep);
        }

        void OnTimer(DispatcherQueueTimer sender, object e)
        {
            try
            {
                if (drawSteps + timerSteps == 0 || clock.Elapsed.TotalMilliseconds - lastStepAt >= PacingStarvedMs)
                    PacedStep(fromTimer: true);
            }
            catch (Exception exception)
            {
                done.TrySetException(exception);
            }
        }

        void OnRendering(object? sender, object e)
        {
            try
            {
                TimeSpan time = ((RenderingEventArgs)e).RenderingTime;
                // Rendering can be raised more than once per frame, with the same time.
                if (previous == time)
                    return;
                double now = clock.Elapsed.TotalMilliseconds;
                double elapsed = first is { } start ? (time - start).TotalSeconds : 0;
                if (previous is { } last)
                {
                    intervals.Add((time - last).TotalMilliseconds);
                    intervalAt.Add(now);
                }

                double dt = previous is { } before ? (time - before).TotalSeconds : 0;
                if (first is null)
                    firstTickAt = now;
                else
                    secondTickAt ??= now;
                first ??= time;
                previous = time;
                renderElapsed = elapsed;

                if (!drawPacing)
                    Step(dt, elapsed);
                else if (elapsed >= seconds)
                    Step(0, elapsed);

                if (elapsed >= seconds)
                {
                    finished = true;
                    done.TrySetResult();
                }
            }
            catch (Exception exception)
            {
                done.TrySetException(exception);
            }
        }

        _result.GcInfoBefore = GcInfoByKind.Read();
        int[] gcBefore = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();
        // Not precise: a precise read suspends the runtime, which would show up as a pause among the GC events.
        long allocatedBefore = GC.GetTotalAllocatedBytes();
        ResetCounters(window, canvas);
        DispatcherQueueTimer? timer = null;
        canvas.Drawn += OnDraw;
        canvas.Attach();
        CompositionTarget.Rendering += OnRendering;
        clock.Start();
        _probeStartUtc = DateTime.UtcNow;
        if (drawPacing)
        {
            timer = dispatcher.CreateTimer();
            timer.Interval = PacingTimerInterval;
            timer.IsRepeating = true;
            timer.Tick += OnTimer;
            timer.Start();
        }

        try
        {
            await WithTimeout(done.Task, TimeSpan.FromSeconds(seconds) + WaitLimit, "the scroll probe");
        }
        finally
        {
            finished = true;
            if (timer is not null)
            {
                timer.Stop();
                timer.Tick -= OnTimer;
            }

            CompositionTarget.Rendering -= OnRendering;
            canvas.Detach();
            canvas.Drawn -= OnDraw;
        }

        // Read before the stats below allocate.
        long allocatedAfter = GC.GetTotalAllocatedBytes();
        TimeSpan pauseAfter = GC.GetTotalPauseDuration();
        int[] gcAfter = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        ReadCounters(window, canvas);
        _result.GcInfoAfter = GcInfoByKind.Read();

        _result.ScrollPacing = drawPacing ? "draw" : "rendering";
        _result.ScrollSeconds = seconds;
        _result.FrameCount = intervals.Count + 1;
        _result.DrawCount = draws.Count;
        _result.WheelStepsSent = wheelSent;
        if (drawPacing)
        {
            _result.PacingDrawSteps = drawSteps;
            _result.PacingTimerSteps = timerSteps;
        }

        _result.FirstTickAtMs = firstTickAt;
        _result.SecondTickAtMs = secondTickAt;
        if (intervals.Count > 0)
        {
            _result.FirstIntervalMs = intervals[0];
            _result.FirstIntervalIncludesSetup = intervals[0] > intervalAt[0];
        }

        // The steady intervals: all but the first, with the index of the tick that closed each.
        var steady = new List<(int Index, double Ms, double AtMs)>(intervals.Count);
        for (int i = 1; i < intervals.Count; i++)
            steady.Add((i + 1, intervals[i], intervalAt[i]));
        List<double> sorted = steady.Select(s => s.Ms).Order().ToList();
        _result.FrameIntervalMedianMs = Percentile(sorted, 0.5);
        _result.FrameIntervalP95Ms = Percentile(sorted, 0.95);
        _result.FrameIntervalMaxMs = sorted.Count > 0 ? sorted[^1] : null;
        _result.IntervalsOver33 = sorted.Count(ms => ms > 33);
        _result.IntervalsOver100 = sorted.Count(ms => ms > 100);
        _result.TopIntervalsMs = steady
            .OrderByDescending(s => s.Ms)
            .Take(5)
            .Select(s => new TopInterval(s.Index, s.Ms, s.AtMs))
            .ToArray();
        if (_result.TopIntervalsMs.Length > 0)
        {
            _result.MaxIntervalIndex = _result.TopIntervalsMs[0].Index;
            _result.MaxIntervalAtMs = _result.TopIntervalsMs[0].AtMs;
        }

        draws.Sort();
        _result.DrawMsP95 = Percentile(draws, 0.95);
        var drawIntervals = new List<double>(drawAt.Count);
        for (int i = 1; i < drawAt.Count; i++)
            drawIntervals.Add(drawAt[i] - drawAt[i - 1]);
        drawIntervals.Sort();
        _result.DrawIntervalMedianMs = Percentile(drawIntervals, 0.5);
        _result.DrawIntervalP95Ms = Percentile(drawIntervals, 0.95);
        _result.DrawIntervalMaxMs = drawIntervals.Count > 0 ? drawIntervals[^1] : null;

        _result.GcCount0Before = gcBefore[0];
        _result.GcCount1Before = gcBefore[1];
        _result.GcCount2Before = gcBefore[2];
        _result.GcCount0After = gcAfter[0];
        _result.GcCount1After = gcAfter[1];
        _result.GcCount2After = gcAfter[2];
        _result.GcPauseTotalMsBeforeProbe = pauseBefore.TotalMilliseconds;
        _result.GcPauseMs = (pauseAfter - pauseBefore).TotalMilliseconds;
        _result.GcTotalAllocatedBytesProbe = allocatedAfter - allocatedBefore;
    }

    /// <summary>
    /// End: the last row drawn, fully, and hit-tested at its center. Then 5 rows spread over the log, each scrolled to
    /// the top (or as near as the end allows): its top edge against the exact one (decimal), and a hit test at its center.
    /// </summary>
    private async Task PrecisionProbeAsync()
    {
        GraphCanvas canvas = _canvas!;
        double rh = canvas.RowHeight;
        long count = canvas.RowCount;

        Task<GraphDrawInfo?> next = NextDrawAsync();
        canvas.ScrollToEnd();
        GraphDrawInfo end = await next ?? _lastDraw ?? throw new InvalidOperationException("no frame was drawn");
        _result.LastRowIndex = end.LastRow;
        _result.LastRowFullyDrawn = end.LastRowFullyDrawn;
        _result.LastRowHitTest = canvas.HitTest(canvas.TopOfRow(end.LastRow) + rh / 2);

        var rows = new long[5];
        var matches = new bool[5];
        double error = 0;
        decimal maxOffset = Math.Max(0, count * (decimal)rh - (decimal)canvas.ViewportHeight);
        for (int k = 0; k < rows.Length; k++)
        {
            long row = (count - 1) * k / (rows.Length - 1);
            next = NextDrawAsync();
            canvas.ScrollToRow(row);
            await next;

            double top = canvas.TopOfRow(row);
            decimal exact = row * (decimal)rh - Math.Min(row * (decimal)rh, maxOffset);
            error = Math.Max(error, Math.Abs(top - (double)exact));
            rows[k] = row;
            matches[k] = canvas.HitTest(top + rh / 2) == row;
        }

        _result.HitTestRows = rows;
        _result.HitTestMatches = matches;
        _result.RowTopErrorPx = error;
    }

    /// <summary>
    /// Selects a visible row the way a press does (<see cref="GraphCanvas.Select"/>, from a plain UI-thread callback,
    /// not from a frame callback). Frames = 1 + the frames rendered before the draw that shows the highlight, so 1
    /// means it showed in the first frame after the press.
    /// </summary>
    private async Task ClickProbeAsync()
    {
        GraphCanvas canvas = _canvas!;
        await Task.Delay(100);
        long row = Math.Min(canvas.FirstVisibleRow + 1, canvas.LastVisibleRow);
        if (row == canvas.SelectedRow)
            row = canvas.FirstVisibleRow;
        if (row < 0 || row == canvas.SelectedRow)
            throw new InvalidOperationException("no visible row to select");

        int rendered = 0;
        var shown = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRendered(object? sender, RenderedEventArgs e) => rendered++;
        void OnDraw(object? sender, GraphDrawInfo info)
        {
            if (info.SelectedRow == row)
                shown.TrySetResult(rendered);
        }

        CompositionTarget.Rendered += OnRendered;
        canvas.DrawCompleted += OnDraw;
        try
        {
            canvas.Select(row);
            _result.ClickToHighlightFrames = 1 + await WithTimeout(shown.Task, DrawWait, "the selected row's draw");
            _result.ClickRow = row;
        }
        finally
        {
            canvas.DrawCompleted -= OnDraw;
            CompositionTarget.Rendered -= OnRendered;
        }
    }

    // ---- GC diagnostics ----

    /// <summary>The GC event listener, or null (the error in <c>gcEventsError</c>) when it cannot start.</summary>
    private GcEventListener? StartGcEvents()
    {
        try
        {
            return new GcEventListener();
        }
        catch (Exception e)
        {
            _result.GcEventsError = e.ToString();
            return null;
        }
    }

    /// <summary>Waits <see cref="GcEventsDrain"/>, disposes the listener and records its events; never throws.</summary>
    private async Task StopGcEventsAsync(GcEventListener? listener)
    {
        if (listener is null)
            return;
        try
        {
            await Task.Delay(GcEventsDrain);
        }
        finally
        {
            try
            {
                listener.Dispose();
                _result.GcEvents = listener.Events(_probeStartUtc);
                _result.GcEventsDropped = listener.Dropped;
                _result.GcEventsError ??= listener.Error
                    ?? (listener.SourceFound ? null : $"no {GcEventListener.RuntimeSource} event source");
            }
            catch (Exception e)
            {
                _result.GcEventsError ??= e.ToString();
            }
        }
    }

    /// <summary><see cref="GC.GetGCMemoryInfo(GCKind)"/> of the last GC of a kind (index 0: none yet).</summary>
    private sealed record GcInfo(
        long Index,
        int Generation,
        bool Concurrent,
        bool Compacted,
        double[] PauseDurationsMs,
        double PauseTimePercentage,
        long MemoryLoadBytes,
        long HighMemoryLoadThresholdBytes,
        long TotalAvailableMemoryBytes,
        long HeapSizeBytes,
        long FragmentedBytes,
        long PromotedBytes)
    {
        public static GcInfo Read(GCKind kind)
        {
            GCMemoryInfo info = GC.GetGCMemoryInfo(kind);
            var pauses = new double[info.PauseDurations.Length];
            for (int i = 0; i < pauses.Length; i++)
                pauses[i] = info.PauseDurations[i].TotalMilliseconds;
            return new GcInfo(
                info.Index,
                info.Generation,
                info.Concurrent,
                info.Compacted,
                pauses,
                info.PauseTimePercentage,
                info.MemoryLoadBytes,
                info.HighMemoryLoadThresholdBytes,
                info.TotalAvailableMemoryBytes,
                info.HeapSizeBytes,
                info.FragmentedBytes,
                info.PromotedBytes);
        }
    }

    private sealed record GcInfoByKind(GcInfo FullBlocking, GcInfo Background, GcInfo Any)
    {
        public static GcInfoByKind Read() =>
            new(GcInfo.Read(GCKind.FullBlocking), GcInfo.Read(GCKind.Background), GcInfo.Read(GCKind.Any));
    }

    /// <summary>
    /// A runtime GC event. <see cref="AtMs"/>: ms since the scroll probe's start, from the event's own time stamp (it
    /// can be negative). GCStart (id 1) has <see cref="Count"/>, <see cref="Depth"/>, <see cref="Reason"/> and
    /// <see cref="Type"/>; GCEnd (2) count and depth; GCTriggered (35) the reason; every other event its payload, as
    /// text. The names are the runtime's gc_reason and gc_type values.
    /// </summary>
    private sealed record GcEvent(
        double AtMs,
        int Id,
        string? Name,
        long? Count = null,
        long? Depth = null,
        long? Reason = null,
        string? ReasonName = null,
        long? Type = null,
        string? TypeName = null,
        Dictionary<string, string>? Payload = null);

    /// <summary>
    /// Records the runtime's GC events (keyword GC, level Informational) from its creation to its disposal. The runtime
    /// raises them on its own dispatch thread; nothing here throws, an error goes to <see cref="Error"/>.
    /// </summary>
    private sealed class GcEventListener : EventListener
    {
        public const string RuntimeSource = "Microsoft-Windows-DotNETRuntime";
        private const EventKeywords GcKeyword = (EventKeywords)0x1;
        private const int MaxEvents = 5000;

        private static readonly string[] Reasons =
        [
            "AllocSmall", "Induced", "LowMemory", "Empty", "AllocLarge", "OutOfSpaceSOH", "OutOfSpaceLOH",
            "InducedNotForced", "GCStress", "LowMemoryBlocking", "InducedCompacting", "LowMemoryHost", "PMFullGC",
            "LowMemoryHostBlocking", "BGCTuningSOH", "BGCTuningLOH", "BGCStepping", "InducedAggressive",
        ];

        private static readonly string[] Types = ["NonConcurrentGC", "BackgroundGC", "ForegroundGC"];

        // Field initializers run before the base constructor, which can already call OnEventSourceCreated.
        private readonly Lock _lock = new();
        private readonly List<(DateTime Utc, GcEvent Event)> _events = new(256);

        public bool SourceFound { get; private set; }
        public int Dropped { get; private set; }
        public string? Error { get; private set; }

        /// <summary>The events so far, <see cref="GcEvent.AtMs"/> since <paramref name="originUtc"/>.</summary>
        public GcEvent[] Events(DateTime originUtc)
        {
            lock (_lock)
                return _events.Select(e => e.Event with { AtMs = (e.Utc - originUtc).TotalMilliseconds }).ToArray();
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            try
            {
                if (eventSource.Name != RuntimeSource)
                    return;
                SourceFound = true;
                EnableEvents(eventSource, EventLevel.Informational, GcKeyword);
            }
            catch (Exception e)
            {
                Error ??= e.ToString();
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            try
            {
                GcEvent record = e.EventId switch
                {
                    1 => new GcEvent(
                        0,
                        e.EventId,
                        e.EventName,
                        Count: Number(e, "Count"),
                        Depth: Number(e, "Depth"),
                        Reason: Number(e, "Reason"),
                        ReasonName: NameOf(Reasons, Number(e, "Reason")),
                        Type: Number(e, "Type"),
                        TypeName: NameOf(Types, Number(e, "Type"))),
                    2 => new GcEvent(0, e.EventId, e.EventName, Count: Number(e, "Count"), Depth: Number(e, "Depth")),
                    35 => new GcEvent(
                        0,
                        e.EventId,
                        e.EventName,
                        Reason: Number(e, "Reason"),
                        ReasonName: NameOf(Reasons, Number(e, "Reason"))),
                    _ => new GcEvent(0, e.EventId, e.EventName, Payload: Payload(e)),
                };
                DateTime utc = e.TimeStamp.ToUniversalTime();
                lock (_lock)
                {
                    if (_events.Count < MaxEvents)
                        _events.Add((utc, record));
                    else
                        Dropped++;
                }
            }
            catch (Exception exception)
            {
                Error ??= exception.ToString();
            }
        }

        private static long? Number(EventWrittenEventArgs e, string name)
        {
            int index = e.PayloadNames?.IndexOf(name) ?? -1;
            return index >= 0 && e.Payload is { } payload && index < payload.Count && payload[index] is IConvertible value
                ? value.ToInt64(CultureInfo.InvariantCulture)
                : null;
        }

        private static string? NameOf(string[] names, long? value) =>
            value is { } v && v >= 0 && v < names.Length ? names[v] : null;

        /// <summary>The payload as text, without ClrInstanceID; null when there is none.</summary>
        private static Dictionary<string, string>? Payload(EventWrittenEventArgs e)
        {
            if (e.PayloadNames is not { Count: > 0 } names || e.Payload is not { } values)
                return null;
            var payload = new Dictionary<string, string>(names.Count, StringComparer.Ordinal);
            for (int i = 0; i < names.Count && i < values.Count; i++)
            {
                if (names[i] != "ClrInstanceID")
                    payload[names[i]] = Convert.ToString(values[i], CultureInfo.InvariantCulture) ?? "";
            }

            return payload.Count > 0 ? payload : null;
        }
    }

    // ---- Helpers ----

    /// <summary>The next draw's info, or null when nothing is drawn within <see cref="DrawWait"/> (no change to draw).</summary>
    private async Task<GraphDrawInfo?> NextDrawAsync()
    {
        GraphCanvas canvas = _canvas!;
        var drawn = new TaskCompletionSource<GraphDrawInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDraw(object? sender, GraphDrawInfo info) => drawn.TrySetResult(info);
        canvas.DrawCompleted += OnDraw;
        try
        {
            return await Task.WhenAny(drawn.Task, Task.Delay(DrawWait)) == drawn.Task ? await drawn.Task : null;
        }
        finally
        {
            canvas.DrawCompleted -= OnDraw;
        }
    }

    /// <summary>Polls <paramref name="value"/> each frame until it is non-null; throws after <see cref="WaitLimit"/>.</summary>
    private static async Task<T> WaitForAsync<T>(Func<T?> value, string what)
        where T : class
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (value() is { } found)
                return found;
            if (watch.Elapsed > WaitLimit)
                throw new TimeoutException($"timed out waiting for {what}");
            await Task.Delay(16);
        }
    }

    private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan limit, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(limit)) != task)
            throw new TimeoutException($"timed out waiting for {what}");
        return await task;
    }

    private static async Task WithTimeout(Task task, TimeSpan limit, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(limit)) != task)
            throw new TimeoutException($"timed out waiting for {what}");
        await task;
    }

    /// <summary>The nearest-rank percentile of <paramref name="sorted"/>, null when it is empty.</summary>
    private static double? Percentile(List<double> sorted, double p) =>
        sorted.Count == 0 ? null : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

    /// <summary>A frame interval of the scroll probe: the closing tick's index, its length, and when it closed.</summary>
    private sealed record TopInterval(int Index, double Ms, double AtMs);

    /// <summary>
    /// spike.json; the gate's fields and the run conditions are checked by windows/scripts/qa-data.sh check, which
    /// prints the scroll probe's diagnostic fields (pacing, interval detail, draw cadence, GCs) as they are.
    /// </summary>
    private sealed class SpikeResult
    {
        public long ParsedCommits { get; set; }
        public double? FirstRowsMs { get; set; }
        public double? FullLoadMs { get; set; }
        public double? FrameIntervalMedianMs { get; set; }
        public double? FrameIntervalP95Ms { get; set; }
        public double? FrameIntervalMaxMs { get; set; }
        public double? DrawMsP95 { get; set; }
        public long? LastRowIndex { get; set; }
        public bool? LastRowFullyDrawn { get; set; }
        public long? LastRowHitTest { get; set; }
        public bool[]? HitTestMatches { get; set; }
        public long[]? HitTestRows { get; set; }
        public double? RowTopErrorPx { get; set; }
        public int? ClickToHighlightFrames { get; set; }
        public long? ClickRow { get; set; }
        public string? Backdrop { get; set; }
        public bool? MicaSupported { get; set; }
        public double? ScrollSeconds { get; set; }
        public int? FrameCount { get; set; }
        public int? DrawCount { get; set; }
        public int? WheelStepsSent { get; set; }
        public string? ClientSize { get; set; }
        public double? RowHeight { get; set; }
        public double? ViewportHeight { get; set; }
        public string? Probes { get; set; }
        public string? ScrollPacing { get; set; }
        public int? PacingDrawSteps { get; set; }
        public int? PacingTimerSteps { get; set; }
        public double? FirstTickAtMs { get; set; }
        public double? SecondTickAtMs { get; set; }
        public double? FirstIntervalMs { get; set; }
        public bool? FirstIntervalIncludesSetup { get; set; }
        public int? MaxIntervalIndex { get; set; }
        public double? MaxIntervalAtMs { get; set; }
        public TopInterval[]? TopIntervalsMs { get; set; }
        public int? IntervalsOver33 { get; set; }
        public int? IntervalsOver100 { get; set; }
        public double? DrawIntervalMedianMs { get; set; }
        public double? DrawIntervalP95Ms { get; set; }
        public double? DrawIntervalMaxMs { get; set; }
        public int? GcCount0Before { get; set; }
        public int? GcCount1Before { get; set; }
        public int? GcCount2Before { get; set; }
        public int? GcCount0After { get; set; }
        public int? GcCount1After { get; set; }
        public int? GcCount2After { get; set; }
        public double? GcPauseTotalMsBeforeProbe { get; set; }
        public double? GcPauseMs { get; set; }
        public long? GcTotalAllocatedBytesProbe { get; set; }
        public string? SubjectText { get; set; }
        public string? GcLatencyMode { get; set; }
        public bool? GcConcurrent { get; set; }
        public bool? GcServer { get; set; }
        public double? ProbeDelaySeconds { get; set; }
        public string? GcLatencyModeDuringProbe { get; set; }
        public GcInfoByKind? GcInfoBefore { get; set; }
        public GcInfoByKind? GcInfoAfter { get; set; }
        public GcEvent[]? GcEvents { get; set; }
        public int? GcEventsDropped { get; set; }
        public string? GcEventsError { get; set; }
        public string[]? Bisect { get; set; }
        public int? LayoutUpdatedCount { get; set; }
        public int? SheetUpdateCount { get; set; }
        public int? TransformToVisualCount { get; set; }
        public int? AutomationEventsCount { get; set; }
        public int? AutomationRowPeersCreated { get; set; }
        public string? Error { get; set; }
    }
}

/// <summary>
/// What the scroll probe (<see cref="SpikeHarness"/>) scrolls and times: a canvas's row count, the row height a step
/// scrolls by, its viewport, whether it is at its top or end (the probe turns round there), a pixel scroll, its draw
/// times (<see cref="Drawn"/>) and its UI Automation counters. The graph's canvas and the diff's share it.
/// </summary>
internal abstract class ScrollProbeTarget
{
    /// <summary>A draw ended, with its time on the CPU (ms).</summary>
    public event Action<double>? Drawn;

    public abstract long RowCount { get; }

    public abstract double RowHeight { get; }

    public abstract double ViewportHeight { get; }

    public abstract bool AtTop { get; }

    public abstract bool AtEnd { get; }

    public abstract DispatcherQueue Dispatcher { get; }

    /// <summary>The automation children requests answered and row peers made since <see cref="ResetCounters"/>.</summary>
    public abstract (int Events, int Peers) Counters { get; }

    public abstract void ScrollByPixels(double dy);

    public abstract void ResetCounters();

    /// <summary>Starts handing the canvas's draws to <see cref="Drawn"/> (the probe's start).</summary>
    public abstract void Attach();

    /// <summary>Stops it (the probe's end), so the canvas keeps no reference to the target.</summary>
    public abstract void Detach();

    protected void OnDrawn(double drawMs) => Drawn?.Invoke(drawMs);
}

/// <summary>The graph's canvas as the scroll probe's target: at the end once the last row shows (the spike's rule).</summary>
internal sealed class GraphScrollTarget : ScrollProbeTarget
{
    private readonly GraphCanvas _canvas;
    private readonly EventHandler<GraphDrawInfo> _handler;

    public GraphScrollTarget(GraphCanvas canvas)
    {
        _canvas = canvas;
        _handler = (_, info) => OnDrawn(info.DrawMs);
    }

    public override long RowCount => _canvas.RowCount;

    public override double RowHeight => _canvas.RowHeight;

    public override double ViewportHeight => _canvas.ViewportHeight;

    public override bool AtTop => _canvas.FirstRow == 0 && _canvas.PixelInRow == 0;

    public override bool AtEnd => _canvas.LastVisibleRow >= _canvas.RowCount - 1;

    public override DispatcherQueue Dispatcher => _canvas.DispatcherQueue;

    public override (int Events, int Peers) Counters =>
        (_canvas.QaAutomationEventsCount, _canvas.QaAutomationRowPeersCreated);

    public override void ScrollByPixels(double dy) => _canvas.ScrollByPixels(dy);

    public override void ResetCounters()
    {
        _canvas.QaAutomationEventsCount = 0;
        _canvas.QaAutomationRowPeersCreated = 0;
    }

    public override void Attach() => _canvas.DrawCompleted += _handler;

    public override void Detach() => _canvas.DrawCompleted -= _handler;
}

/// <summary>The diff's canvas as the scroll probe's target: a step is one line's height; at the end once the last
/// row's bottom edge is on the viewport's.</summary>
internal sealed class DiffScrollTarget : ScrollProbeTarget
{
    private readonly DiffTableCanvas _canvas;
    private readonly EventHandler<DiffDrawInfo> _handler;

    public DiffScrollTarget(DiffTableCanvas canvas)
    {
        _canvas = canvas;
        _handler = (_, info) => OnDrawn(info.DrawMs);
    }

    public override long RowCount => _canvas.RowCount;

    public override double RowHeight => _canvas.LineHeight;

    public override double ViewportHeight => _canvas.ViewportHeight;

    public override bool AtTop => _canvas.AtTop;

    public override bool AtEnd => _canvas.AtEnd;

    public override DispatcherQueue Dispatcher => _canvas.DispatcherQueue;

    public override (int Events, int Peers) Counters =>
        (_canvas.QaAutomationEventsCount, _canvas.QaAutomationRowPeersCreated);

    public override void ScrollByPixels(double dy) => _canvas.ScrollByPixels(dy);

    public override void ResetCounters()
    {
        _canvas.QaAutomationEventsCount = 0;
        _canvas.QaAutomationRowPeersCreated = 0;
    }

    public override void Attach() => _canvas.DrawCompleted += _handler;

    public override void Detach() => _canvas.DrawCompleted -= _handler;
}
#endif
