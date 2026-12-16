#if HISTQ_QA
// QA builds `-HistqTerminalSpike <repoFolder>` (M10 task 1.4, gate T1): the ConPTY host and the terminal page measured
// in the main window, written to `<stateDir>\Probes\terminal-gate.json` and graded by
// `windows/scripts/qa-data.sh check-terminal-gate`.
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Histq.App.Shell;
using Histq.App.Terminal;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App;

/// <summary>
/// <c>-HistqTerminalSpike &lt;repoFolder&gt;</c> (QA builds, with <c>-HistqStateDir</c> only; refused otherwise, exit 2):
/// a probe panel over the first window holds two <see cref="TerminalWebView"/>s, each on its own
/// <see cref="PseudoConsoleProcess"/> running the default shell (a provisional resolver until task 2.2: <c>pwsh.exe</c>
/// from an absolute PATH entry or <c>%ProgramFiles%\PowerShell\7</c>, else Windows PowerShell; <c>-NoLogo</c>), or the
/// spike's <c>-HistqTerminalShell &lt;cmd|powershell|pwsh&gt;</c> (cmd: <c>%SystemRoot%\System32\cmd.exe</c>, no
/// arguments; another value refused, exit 2; a chosen shell not found fails the shell step), in
/// <c>&lt;repoFolder&gt;</c> with the app's environment minus <c>HISTQ_*</c> plus TERM and COLORTERM.
/// <list type="bullet">
/// <item><c>firstPromptMs</c>: host clock from the start request (before the view exists) to the page's probe message
/// sent in the animation frame after a parsed write left text ending in <c>&gt;</c> before the cursor;
/// <c>firstPromptWarmMs</c> the same for the second terminal, the first still open.</item>
/// <item><c>echo*</c>: 200 letters through <c>Input.dispatchKeyEvent</c> (keyDown with text, keyUp), one at a time, 20 per
/// line then Esc; each timed on the page clock from its <c>keydown</c>'s timeStamp to the animation frame after the parse
/// that put that letter at its own cell with the cursor past it. <c>hostShellEcho*</c>: per letter on the host clock,
/// from the page's <c>input</c> message reaching the host to the first output bytes from the process after it (shell
/// and ConPTY round trip); the rest of <c>echo*</c> is the page and the host's output post. <c>echoBreakdown</c>: per
/// sample on the page clock, median and p95 of keydown to the page's <c>input</c> post (<c>keyToPost</c>), to the first
/// <c>output</c> message or write after it (<c>roundTrip</c>), to the parse that drew the letter (<c>parse</c>) and to the
/// sample's animation frame (<c>frameWait</c>), a part null when its stamp never fired; plus the medians from the first
/// write after the input post whose text outside escape sequences holds the letter, to that parse
/// (<c>writeToParseMedianMs</c>) and from the first write after the post (<c>firstWriteToLetterWriteMedianMs</c>).
/// <c>hostLetterEcho*</c>: per letter on the host clock, from its input to the first output chunk holding it outside
/// escape sequences; <c>hostChunksBeforeLetterMedian</c> the chunks before that one (0: the first chunk held it); the
/// sample counts in <c>hostLetterEchoSamples</c> and <c>writeToParseSamples</c> (a letter never matched is left out).
/// <c>breakdownHooks</c> the page
/// hooks that attached (postMessage, write, onData, outputListener); <c>pageFrameIntervalMs</c> the median
/// animation-frame interval in a 400 ms burst before the letters (a frame loop while typing would change the echo).</item>
/// <item><c>cat*</c>: the shell prints <c>terminal-5mb.txt</c> (in the folder or its parent; <c>qa-data.sh
/// fixtures</c>): <c>catDoneMs</c> host clock from the command's write to the page's message in the frame after its
/// sentinel line was parsed, <c>catHostSentinelMs</c> to the sentinel's bytes in the host's output, and the largest
/// gap between host <c>CompositionTarget.Rendering</c> ticks and page animation frames meanwhile (null under 2).</item>
/// </list>
/// Plus the views' counters, OSC 52 count and the first shell's exit code after <c>exit</c>. Every measure is null until
/// measured. Exit 0 when every step ran and T1's limits hold, 1 otherwise, 3 on the watchdog. Never records environment
/// values, paths or typed text.
/// </summary>
internal sealed class QaTerminalRun
{
    private const string Flag = "-HistqTerminalSpike";
    private const string ShellFlag = "-HistqTerminalShell";
    private const string FixtureName = "terminal-5mb.txt";

    /// <summary>The fixture's last line (qa-data.sh fixtures; keep in sync). No space: ConPTY never splits it.</summary>
    private const string Sentinel = "QA-TERMINAL-5MB-SENTINEL-7F3A9C";

    private const int Samples = 200;
    private const int LineSamples = 20;
    private const string Letters = "abcdefghijklmnopqrstuvwxyz";

    /// <summary>The page's animation-frame burst before the letters (<c>pageFrameIntervalMs</c>), under <see cref="Idle"/>.</summary>
    private const string FrameBurstMs = "400";

    private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FirstEchoLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EchoLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClearLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CatLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    private static readonly byte[] SentinelBytes = Encoding.ASCII.GetBytes(Sentinel);

    /// <summary>The page hook (Runtime.evaluate, once per page): probe messages are flat <c>{type:'probe', kind}</c>.</summary>
    private const string HookScript = """
        (() => {
          const t = globalThis.histqTerminal;
          const term = t && t.term;
          if (!term) return 'no-term';
          if (globalThis.histqProbe) return 'ok';
          const SENTINEL = %SENTINEL%;
          const post = (m) => window.chrome.webview.postMessage(Object.assign({ type: 'probe' }, m));
          const buf = () => term.buffer.active;
          const text = (row) => { const line = buf().getLine(row); return line ? line.translateToString(true) : ''; };
          const cursorRow = () => buf().baseY + buf().cursorY;
          const linear = () => cursorRow() * term.cols + buf().cursorX;
          const cellAt = (offset) => {
            const line = buf().getLine(Math.floor(offset / term.cols));
            const cell = line && line.getCell(offset % term.cols);
            return cell ? cell.getChars() : '';
          };
          const atPrompt = () => text(cursorRow()).slice(0, buf().cursorX).trimEnd().endsWith('>');
          const p = { prompted: false, start: -1, typed: 0, pending: [], samples: [], watch: false, seen: false,
            frames: 0, gap: 0, last: 0, keyToPost: [], roundTrip: [], parse: [], frameWait: [], intervals: [],
            writeToParse: [], firstToLetter: [], hooks: [], posted: false, wrote: false };
          // Echo breakdown stamps on each pending sample: t1 its input post, t2 the first output after it. Each hook
          // fails soft; breakdown() names the ones that attached. A post stamped by the postMessage wrap is not stamped
          // again by the onData backstop, nor a write by the output listener.
          const stampInput = (now) => { const s = p.pending.find((x) => x.t1 < 0); if (s) s.t1 = now; };
          const stampOutput = (now) => { const s = p.pending.find((x) => x.t1 >= 0 && x.t2 < 0); if (s) s.t2 = now; };
          // t2L: the first write after t1 whose text outside escape sequences holds the sample's letter (CSI and OSC
          // end in letters too: ESC[?25l). The sample's scanner state (sc.s: 0 ground, 1 ESC, 2 CSI, 3 OSC, 4 OSC's
          // ESC) carries across writes; nothing is scanned while no sample waits for its letter (the 5 MB print).
          const holds = (d, ch, sc) => {
            const code = ch.charCodeAt(0);
            const n = typeof d === 'string' || d instanceof Uint8Array ? d.length : 0;
            for (let i = 0; i < n; i++) {
              const c = typeof d === 'string' ? d.charCodeAt(i) : d[i];
              switch (sc.s) {
                case 0: if (c === 0x1b) sc.s = 1; else if (c === code) return true; break;
                case 1: sc.s = c === 0x5b ? 2 : c === 0x5d ? 3 : c >= 0x20 && c <= 0x2f ? 1 : 0; break;
                case 2: if (c >= 0x40 && c <= 0x7e) sc.s = 0; break;
                case 3: if (c === 0x07) sc.s = 0; else if (c === 0x1b) sc.s = 4; break;
                default: sc.s = c === 0x5c ? 0 : 3; break;
              }
            }
            return false;
          };
          const stampLetter = (d, now) => {
            const s = p.pending.find((x) => x.t1 >= 0 && x.t2L < 0);
            if (s && holds(d, s.ch, s.sc)) s.t2L = now;
          };
          const wv = window.chrome.webview;
          try {
            const send = wv.postMessage;
            const wrapped = function (m) {
              if (m && m.type === 'input') { stampInput(performance.now()); p.posted = true; }
              return send.apply(this || wv, arguments);
            };
            wv.postMessage = wrapped;
            if (window.chrome.webview.postMessage === wrapped) p.hooks.push('postMessage');
          } catch (e) { /* non-writable: the onData backstop stamps t1 */ }
          try {
            const write = term.write;
            const wrapped = function (data) {
              const now = performance.now();
              stampOutput(now);
              stampLetter(data, now);
              p.wrote = true;
              return write.apply(this, arguments);
            };
            term.write = wrapped;
            if (term.write === wrapped) p.hooks.push('write');
          } catch (e) { /* the output listener stamps t2 */ }
          // Runs after the page's own onData handler (its input post) and message listener (its term.write).
          try {
            term.onData(() => { if (!p.posted) stampInput(performance.now()); p.posted = false; });
            p.hooks.push('onData');
          } catch (e) { /* t1 stays unset */ }
          try {
            wv.addEventListener('message', (e) => {
              if (e.data && e.data.type === 'output' && !p.wrote) {
                const now = performance.now();
                stampOutput(now);
                stampLetter(e.data.data, now);
              }
              p.wrote = false;
            });
            p.hooks.push('outputListener');
          } catch (e) { /* t2 stays unset */ }
          const checkPrompt = () => {
            if (p.prompted || !atPrompt()) return;
            p.prompted = true;
            requestAnimationFrame(() => post({ kind: 'prompt' }));
          };
          const checkEcho = () => {
            const done = [];
            while (p.pending.length) {
              const s = p.pending[0];
              if (linear() < p.start + s.k + 1 || cellAt(p.start + s.k) !== s.ch) break;
              done.push(p.pending.shift());
            }
            if (!done.length) return;
            const parsed = performance.now();
            requestAnimationFrame(() => {
              const now = performance.now();
              for (const s of done) {
                p.samples.push(now - s.t);
                if (s.t1 >= 0) p.keyToPost.push(s.t1 - s.t);
                if (s.t1 >= 0 && s.t2 >= 0) p.roundTrip.push(s.t2 - s.t1);
                if (s.t2 >= 0) p.parse.push(parsed - s.t2);
                if (s.t2L >= 0) p.writeToParse.push(parsed - s.t2L);
                if (s.t2 >= 0 && s.t2L >= 0) p.firstToLetter.push(s.t2L - s.t2);
                p.frameWait.push(now - parsed);
              }
              post({ kind: 'echo', n: p.samples.length });
            });
          };
          const frame = (ts) => {
            if (!p.watch) return;
            if (p.frames > 0) p.gap = Math.max(p.gap, ts - p.last);
            p.last = ts;
            p.frames++;
            requestAnimationFrame(frame);
          };
          const checkSentinel = () => {
            if (!p.watch || p.seen) return;
            const row = cursorRow();
            for (let r = Math.max(0, row - 8); r <= row; r++) {
              if (!text(r).includes(SENTINEL)) continue;
              p.seen = true;
              requestAnimationFrame(() => {
                p.watch = false;
                post({ kind: 'sentinel', gap: p.gap, frames: p.frames });
              });
              return;
            }
          };
          // On the window in capture: before xterm's own capture listener on the textarea, which sends a letter
          // (onData, the input post) inside the keydown.
          window.addEventListener('keydown', (e) => {
            if (e.target === term.textarea && p.start >= 0 && e.key.length === 1)
              p.pending.push({ t: e.timeStamp, ch: e.key, k: p.typed++, t1: -1, t2: -1, t2L: -1, sc: { s: 0 } });
          }, true);
          term.onWriteParsed(() => { checkPrompt(); checkEcho(); checkSentinel(); });
          globalThis.histqProbe = {
            beginLine() { p.start = linear(); p.typed = 0; p.pending = []; return 'ok'; },
            endLine() { p.start = -1; p.pending = []; return 'ok'; },
            cleared() { return linear() === p.start && cellAt(p.start).trim() === ''; },
            newPrompt() { return Math.floor(p.start / term.cols) < cursorRow() && atPrompt(); },
            samples() { return JSON.stringify(p.samples); },
            breakdown() {
              return JSON.stringify({ keyToPost: p.keyToPost, roundTrip: p.roundTrip, parse: p.parse,
                frameWait: p.frameWait, writeToParse: p.writeToParse, firstToLetter: p.firstToLetter,
                intervals: p.intervals, hooks: p.hooks });
            },
            frameIntervals(ms) {
              p.intervals = [];
              const start = performance.now();
              let last = -1;
              const step = (ts) => {
                if (last >= 0) p.intervals.push(ts - last);
                last = ts;
                if (ts - start < ms) requestAnimationFrame(step);
              };
              requestAnimationFrame(step);
              return 'ok';
            },
            watchSentinel() { p.watch = true; p.seen = false; p.frames = 0; p.gap = 0; requestAnimationFrame(frame); return 'ok'; },
            focus() { term.focus(); return 'ok'; },
            osc52() { return t.counters.osc52; },
            renderer() {
              const r = t.counters.renderer;
              if (r !== 'webgl') return r;
              for (const canvas of document.querySelectorAll('.xterm-screen canvas')) {
                const gl = canvas.getContext('webgl2');
                if (!gl) continue;
                const info = gl.getExtension('WEBGL_debug_renderer_info');
                const name = String(gl.getParameter(info ? info.UNMASKED_RENDERER_WEBGL : gl.RENDERER));
                return /SwiftShader|Basic Render|WARP|llvmpipe|software/i.test(name) ? 'software' : 'webgl';
              }
              return 'webgl';
            },
          };
          checkPrompt();
          return 'ok';
        })()
        """;

    private readonly string? _folder;

    /// <summary><c>-HistqTerminalShell</c>'s value: null without the flag, empty when it has no value.</summary>
    private readonly string? _shellChoice;
    private readonly TerminalProbe _result = new();
    private readonly Lock _gate = new();
    private readonly List<Term> _terminals = [];
    private readonly TaskCompletionSource<string> _broken = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _file = string.Empty;
    private string _step = "load";
    private int _finished;
    private long _lastHostFrame;
    private long _maxHostGap;
    private int _hostFrames;

    private QaTerminalRun(string? folder, string? shellChoice)
    {
        _folder = folder;
        _shellChoice = shellChoice;
    }

    /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqTerminalSpike</c>.</summary>
    public static QaTerminalRun? Read(IReadOnlyList<string> arguments)
    {
        if (!arguments.Contains(Flag, StringComparer.Ordinal))
            return null;
        var flags = new LaunchFlags(arguments);
        return new QaTerminalRun(
            QaFlags.NonEmpty(flags.String(Flag)),
            arguments.Contains(ShellFlag, StringComparer.Ordinal) ? flags.String(ShellFlag) ?? string.Empty : null);
    }

    /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
    public void Start(WindowManager windows, Task ready, StatePaths paths)
    {
        _file = Path.Combine(paths.Root, "Probes", "terminal-gate.json");
        lock (_gate)
            _result.StateDirMode = paths.IsStateDirMode;
        string? refusal = !paths.IsStateDirMode
            ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the terminal run works only in state-dir runs"
            : _folder is null || !Path.IsPathFullyQualified(_folder) || !Directory.Exists(_folder)
                ? $"refused: {Flag} needs an existing, fully qualified folder"
                : _shellChoice is not (null or "cmd" or "powershell" or "pwsh")
                    ? $"refused: {ShellFlag} takes cmd, powershell or pwsh"
                    : null;
        if (refusal is not null)
        {
            _ = RefuseAsync(ready, refusal);
            return;
        }

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        _ = Task.Delay(Watchdog).ContinueWith(
            _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
            TaskScheduler.Default);
        Application.Current.UnhandledException += (_, e) =>
        {
            lock (_gate)
                _result.Crash = true;
            Finish(e.Exception.GetType().Name, 1, "crash");
        };
        _ = RunAsync(windows, ready);
    }

    private async Task RefuseAsync(Task ready, string reason)
    {
        await ready;
        lock (_gate)
        {
            _result.Refused = true;
            _result.Refusal = reason;
        }

        await Task.Run(() => Finish(reason, 2, "refused"));
    }

    private async Task RunAsync(WindowManager windows, Task ready)
    {
        string? failure = null;
        Grid? root = null;
        Grid? panel = null;
        try
        {
            // Resumes on the UI thread, as every await below.
            await ready;
            await windows.QaSettleAsync(SettleLimit);

            _step = "window";
            root = windows.Windows.FirstOrDefault()?.Content as Grid
                   ?? throw new InvalidOperationException("no main window with a Grid root");
            panel = new Grid { Background = new SolidColorBrush(ColorHelper.FromArgb(255, 0x25, 0x25, 0x27)) };
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRowSpan(panel, Math.Max(1, root.RowDefinitions.Count));
            Grid.SetColumnSpan(panel, Math.Max(1, root.ColumnDefinitions.Count));
            Canvas.SetZIndex(panel, 1000);
            root.Children.Add(panel);
            Step("window");

            _step = "shell";
            string shell = ResolveShell(_shellChoice) is { } found && Path.IsPathFullyQualified(found) && File.Exists(found)
                ? found
                : throw new InvalidOperationException("the chosen shell was not found");
            Dictionary<string, string> environment = ShellEnvironment();
            string fixture = FixturePath(_folder!)
                             ?? throw new InvalidOperationException($"{FixtureName} is in neither the folder nor its parent");
            lock (_gate)
                _result.Shell = Path.GetFileName(shell);
            Step("shell");

            _step = "cold";
            Term first = await OpenAsync(panel, 0, shell, environment);
            lock (_gate)
            {
                _result.FirstPromptMs = first.PromptMs;
                _result.Columns = first.View.Columns;
                _result.Rows = first.View.Rows;
            }

            Step("cold");

            _step = "echo";
            await EchoAsync(first);
            Step("echo");

            _step = "cat";
            await CatAsync(first, shell, fixture);
            Step("cat");

            _step = "warm";
            Term second = await OpenAsync(panel, 1, shell, environment);
            lock (_gate)
            {
                _result.FirstPromptWarmMs = second.PromptMs;
                _result.Warm = true;
            }

            Step("warm");

            _step = "counters";
            string? renderer = (await EvalAsync(first.View, "histqProbe.renderer()")).GetString();
            int osc52 = 0;
            foreach (Term term in _terminals)
                osc52 += (await EvalAsync(term.View, "histqProbe.osc52()")).GetInt32();
            lock (_gate)
            {
                _result.Renderer = renderer;
                _result.Osc52 = osc52;
            }

            Step("counters");

            _step = "exit";
            first.Process.Write("exit\r"u8);
            int code = await WaitAsync(first.Exited.Task, ExitLimit, "the first shell did not exit after exit");
            lock (_gate)
                _result.ExitCode = code;
            Step("exit");
        }
        catch (Exception error)
        {
            failure = error is TimeoutException or InvalidOperationException
                ? $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}"
                : $"{_step}: {error.GetType().Name}";
            lock (_gate)
                _result.FailedStep = _step;
        }

        CompositionTarget.Rendering -= OnHostFrame;
        lock (_gate)
        {
            _result.NonOriginRequests = _terminals.Sum(term => term.View.NonOriginRequests);
            _result.DroppedMessages = _terminals.Sum(term => term.View.DroppedMessages);
            _result.ReplayInputDropped = _terminals.Sum(term => term.View.ReplayInputDropped);
        }

        foreach (Term term in _terminals)
        {
            term.Process.Dispose();
            term.View.Close();
        }

        if (panel is not null)
            root?.Children.Remove(panel);
        failure ??= Check();
        windows.QaQuit();
        await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
    }

    /// <summary>A terminal in <paramref name="row"/> of the panel, timed from the start request to its first prompt.</summary>
    private async Task<Term> OpenAsync(Grid panel, int row, string shell, Dictionary<string, string> environment)
    {
        long start = Stopwatch.GetTimestamp();
        var view = new TerminalWebView();
        var process = new PseudoConsoleProcess();
        var term = new Term(view, process);
        _terminals.Add(term);
        view.PauseReading = process.PauseReading;
        view.ResumeReading = process.ResumeReading;
        process.Output += term.OnOutput;
        process.Exited += code => term.Exited.TrySetResult(code);
        view.Input += bytes =>
        {
            term.CountLetters(bytes, Stopwatch.GetTimestamp());
            process.Write(bytes);
        };
        view.Resized += (columns, rows) => Resize(process, columns, rows);
        view.Ready += () => term.Ready.TrySetResult();
        view.QaProbe += term.OnProbe;
        view.Failed += reason => _broken.TrySetResult("the terminal view failed: " + reason);
        Grid.SetRow(view, row);
        panel.Children.Add(view);

        await view.LoadAsync(TerminalViewOptions.Default, replay: false);
        await WaitAsync(term.Ready.Task, StartLimit, "the terminal page did not get ready");
        short columns = view.Columns > 0 ? view.Columns : (short)120;
        short rows = view.Rows > 0 ? view.Rows : (short)30;
        process.Start(shell, IsCmd(shell) ? [] : ["-NoLogo"], _folder!, environment, columns, rows);
        if ((await EvalAsync(view, HookScript.Replace("%SENTINEL%", JsonSerializer.Serialize(Sentinel), StringComparison.Ordinal))).GetString() != "ok")
            throw new InvalidOperationException("the page hook did not install");
        await WaitAsync(term.Prompt.Task, StartLimit, "no prompt was drawn");
        term.PromptMs = Ms(start, term.PromptAt);
        return term;
    }

    /// <summary>200 letters, 20 per line, each awaited before the next; the line cleared after each 20.</summary>
    private async Task EchoAsync(Term term)
    {
        TerminalWebView view = term.View;
        (view.Content as Control)?.Focus(FocusState.Programmatic);
        try
        {
            // The window launched by exec may not be in front: the page acts focused anyway.
            await view.QaCallDevToolsProtocolAsync("Emulation.setFocusEmulationEnabled", """{"enabled":true}""");
        }
        catch (Exception)
        {
            // Best effort (an experimental method): the keys still go to the focused textarea.
        }

        await EvalAsync(view, "histqProbe.focus()");
        // The display's frame interval, in a burst before the letters: a rAF loop while typing would change the echo.
        await EvalAsync(view, "histqProbe.frameIntervals(" + FrameBurstMs + ")");
        await Task.Delay(Idle);
        term.Counting = true;
        for (int line = 0; line < Samples / LineSamples; line++)
        {
            await EvalAsync(view, "histqProbe.beginLine()");
            for (int i = 0; i < LineSamples; i++)
            {
                int k = line * LineSamples + i;
                await KeyAsync(view, Letters[k % Letters.Length]);
                if (!await WaitAsync(term.Echoes.WaitAsync(k == 0 ? FirstEchoLimit : EchoLimit), EchoLimit + FirstEchoLimit, "echo"))
                    throw new TimeoutException($"sample {k + 1} was not echoed");
                await Task.Delay(Pace);
            }

            await ClearLineAsync(term);
        }

        term.Counting = false;
        double[] samples = JsonSerializer.Deserialize<double[]>(
            (await EvalAsync(view, "histqProbe.samples()")).GetString() ?? "[]") ?? [];
        Array.Sort(samples);
        double[] shell = term.ShellEchoes();
        Array.Sort(shell);
        lock (_gate)
        {
            _result.EchoSamples = samples.Length;
            _result.EchoInputLetters = term.TypedLetters;
            if (samples.Length > 0)
            {
                _result.EchoMedianMs = Median(samples);
                _result.EchoP95Ms = P95(samples);
                _result.EchoMaxMs = Round(samples[^1]);
            }

            if (shell.Length > 0)
            {
                _result.HostShellEchoMedianMs = Median(shell);
                _result.HostShellEchoP95Ms = P95(shell);
            }
        }

        // Diagnostics only, after the gated numbers are recorded.
        PageBreakdown page = JsonSerializer.Deserialize<PageBreakdown>(
            (await EvalAsync(view, "histqProbe.breakdown()")).GetString() ?? "{}", QaFlags.JsonOptions) ?? new();
        lock (_gate)
        {
            (double? keyToPostMedian, double? keyToPostP95) = Stats(page.KeyToPost);
            (double? roundTripMedian, double? roundTripP95) = Stats(page.RoundTrip);
            (double? parseMedian, double? parseP95) = Stats(page.Parse);
            (double? frameWaitMedian, double? frameWaitP95) = Stats(page.FrameWait);
            _result.EchoBreakdown = new EchoBreakdown
            {
                KeyToPostMedianMs = keyToPostMedian,
                KeyToPostP95Ms = keyToPostP95,
                RoundTripMedianMs = roundTripMedian,
                RoundTripP95Ms = roundTripP95,
                ParseMedianMs = parseMedian,
                ParseP95Ms = parseP95,
                FrameWaitMedianMs = frameWaitMedian,
                FrameWaitP95Ms = frameWaitP95,
                WriteToParseMedianMs = Stats(page.WriteToParse).Median,
                FirstWriteToLetterWriteMedianMs = Stats(page.FirstToLetter).Median,
                WriteToParseSamples = page.WriteToParse.Length,
            };
            _result.PageFrameIntervalMs = Stats(page.Intervals).Median;
            _result.BreakdownHooks = [.. page.Hooks];
            (double[] letterEchoes, double[] chunksBefore) = term.LetterEchoes();
            (_result.HostLetterEchoMedianMs, _result.HostLetterEchoP95Ms) = Stats(letterEchoes);
            _result.HostChunksBeforeLetterMedian = Stats(chunksBefore).Median;
            _result.HostLetterEchoSamples = letterEchoes.Length;
        }

        if (term.TypedLetters != Samples)
            throw new InvalidOperationException($"the shell got {term.TypedLetters} typed letters, not {Samples}");
    }

    /// <summary>Esc clears the line; else Ctrl+C and a new prompt.</summary>
    private async Task ClearLineAsync(Term term)
    {
        await KeyAsync(term.View, '\x1b');
        if (!await UntilAsync(term.View, "histqProbe.cleared()", ClearLimit))
        {
            term.Process.Write([0x03]);
            if (!await UntilAsync(term.View, "histqProbe.newPrompt()", ClearLimit))
                throw new TimeoutException("the typing line did not clear (Esc, then Ctrl+C)");
        }

        await EvalAsync(term.View, "histqProbe.endLine()");
    }

    /// <summary>The 5 MB print: page sentinel, host sentinel, host and page frame gaps.</summary>
    private async Task CatAsync(Term term, string shell, string fixture)
    {
        string command = IsCmd(shell) ? $"type \"{fixture}\"\r" : $"Get-Content -Raw -LiteralPath '{fixture}'\r";
        await EvalAsync(term.View, "histqProbe.watchSentinel()");
        _lastHostFrame = 0;
        _maxHostGap = 0;
        _hostFrames = 0;
        CompositionTarget.Rendering += OnHostFrame;
        long start = Stopwatch.GetTimestamp();
        term.ArmScan();
        term.Process.Write(Encoding.UTF8.GetBytes(command));
        try
        {
            await WaitAsync(term.Sentinel.Task, CatLimit, "the sentinel line was not drawn");
        }
        finally
        {
            CompositionTarget.Rendering -= OnHostFrame;
        }

        lock (_gate)
        {
            _result.CatDoneMs = Ms(start, term.SentinelAt);
            _result.CatHostSentinelMs = term.HostSentinelAt is > 0 and var at ? Ms(start, at) : null;
            _result.HostFrames = _hostFrames;
            _result.MaxHostFrameGapMs = _hostFrames >= 2 ? Round(Stopwatch.GetElapsedTime(0, _maxHostGap).TotalMilliseconds) : null;
            _result.PageFrames = term.PageFrames;
            _result.MaxPageFrameGapMs = term.PageFrames >= 2 ? Round(term.PageGap) : null;
        }
    }

    private void OnHostFrame(object? sender, object e)
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastHostFrame != 0)
            _maxHostGap = Math.Max(_maxHostGap, now - _lastHostFrame);
        _lastHostFrame = now;
        _hostFrames++;
    }

    private static void Resize(PseudoConsoleProcess process, short columns, short rows)
    {
        try
        {
            process.Resize(columns, rows);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Windows refused the size: the next resize tries again.
        }
    }

    /// <summary>A printable letter as one keyDown with its text (Chromium's keydown and keypress of one keystroke; xterm
    /// sends the letter in the keydown and cancels it, so the keypress never types it again), then keyUp; Esc as
    /// rawKeyDown and keyUp.</summary>
    private static async Task KeyAsync(TerminalWebView view, char key)
    {
        bool escape = key == '\x1b';
        string name = escape ? "Escape" : key.ToString();
        string code = escape ? "Escape" : "Key" + char.ToUpperInvariant(key);
        int virtualKey = escape ? 27 : char.ToUpperInvariant(key);
        if (escape)
            await DispatchAsync(view, new { type = "rawKeyDown", key = name, code, windowsVirtualKeyCode = virtualKey, nativeVirtualKeyCode = virtualKey });
        else
            await DispatchAsync(view, new { type = "keyDown", text = name, unmodifiedText = name, key = name, code, windowsVirtualKeyCode = virtualKey, nativeVirtualKeyCode = virtualKey });
        await DispatchAsync(view, new { type = "keyUp", key = name, code, windowsVirtualKeyCode = virtualKey, nativeVirtualKeyCode = virtualKey });
    }

    private static async Task DispatchAsync(TerminalWebView view, object parameters)
    {
        if (await view.QaCallDevToolsProtocolAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(parameters)) is null)
            throw new InvalidOperationException("the page's WebView2 is gone");
    }

    /// <summary>Runtime.evaluate's value (by value); a script that threw or a gone page fails the step.</summary>
    private static async Task<JsonElement> EvalAsync(TerminalWebView view, string expression)
    {
        string? json = await view.QaCallDevToolsProtocolAsync(
            "Runtime.evaluate", JsonSerializer.Serialize(new { expression, returnByValue = true }));
        if (json is null)
            throw new InvalidOperationException("the page's WebView2 is gone");
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.TryGetProperty("exceptionDetails", out _) || !root.TryGetProperty("result", out JsonElement result))
            throw new InvalidOperationException("a probe script threw");
        return result.TryGetProperty("value", out JsonElement value) ? value.Clone() : default;
    }

    /// <summary>Polls a boolean page check (outside the measured windows).</summary>
    private async Task<bool> UntilAsync(TerminalWebView view, string expression, TimeSpan limit)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < limit)
        {
            if (_broken.Task.IsCompleted)
                throw new InvalidOperationException(await _broken.Task);
            if ((await EvalAsync(view, expression)).ValueKind == JsonValueKind.True)
                return true;
            await Task.Delay(Poll);
        }

        return false;
    }

    private async Task<T> WaitAsync<T>(Task<T> task, TimeSpan limit, string what)
    {
        Task done = await Task.WhenAny(task, _broken.Task, Task.Delay(limit));
        if (done == task)
            return await task;
        if (done == _broken.Task)
            throw new InvalidOperationException(await _broken.Task);
        throw new TimeoutException(what);
    }

    private Task WaitAsync(Task task, TimeSpan limit, string what) =>
        WaitAsync(task.ContinueWith(_ => true, TaskScheduler.Default), limit, what);

    /// <summary>The shell for <c>-HistqTerminalShell</c>'s <paramref name="choice"/> (QA spike): <c>cmd</c>
    /// <c>%SystemRoot%\System32\cmd.exe</c>, <c>powershell</c> Windows PowerShell, <c>pwsh</c> <see cref="Pwsh"/> (null
    /// when not found); without the flag <see cref="Pwsh"/>, else Windows PowerShell (task 2.2 replaces this).</summary>
    private static string? ResolveShell(string? choice) => choice switch
    {
        "cmd" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
        "powershell" => WindowsPowerShell(),
        "pwsh" => Pwsh(),
        _ => Pwsh() ?? WindowsPowerShell(),
    };

    /// <summary><c>pwsh.exe</c> from an absolute PATH entry or <c>%ProgramFiles%\PowerShell\7</c>; null when in
    /// neither.</summary>
    private static string? Pwsh()
    {
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string folder = entry.Trim().Trim('"');
            if (folder.Length > 0 && Path.IsPathFullyQualified(folder) && File.Exists(Path.Combine(folder, "pwsh.exe")))
                return Path.Combine(folder, "pwsh.exe");
        }

        string seven = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        return File.Exists(seven) ? seven : null;
    }

    private static string WindowsPowerShell() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

    /// <summary>cmd takes no arguments and prints with <c>type</c>; PowerShell gets <c>-NoLogo</c>.</summary>
    private static bool IsCmd(string shell) => Path.GetFileName(shell).Equals("cmd.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>The app's environment minus <c>HISTQ_*</c> and <c>=</c> names, plus TERM and COLORTERM.</summary>
    private static Dictionary<string, string> ShellEnvironment()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value && name.Length > 0
                && !name.Contains('=', StringComparison.Ordinal)
                && !name.StartsWith("HISTQ_", StringComparison.OrdinalIgnoreCase))
            {
                environment[name] = value;
            }
        }

        environment["TERM"] = "xterm-256color";
        environment["COLORTERM"] = "truecolor";
        return environment;
    }

    /// <summary>The fixture's path relative to the shell's folder: in it, or in its parent; null when in neither.</summary>
    private static string? FixturePath(string folder)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(folder);
        if (File.Exists(Path.Combine(trimmed, FixtureName)))
            return FixtureName;
        return Path.GetDirectoryName(trimmed) is { } parent && File.Exists(Path.Combine(parent, FixtureName))
            ? @"..\" + FixtureName
            : null;
    }

    /// <summary>T1's limits on what was recorded; null when every one holds.</summary>
    private string? Check()
    {
        lock (_gate)
        {
            TerminalProbe r = _result;
            return r.FailedStep is { } step ? $"{step}: the step failed"
                : r.Crash ? "the app crashed"
                : r.EchoSamples is not >= Samples ? "fewer than 200 echo samples"
                : r.EchoP95Ms is not <= 50 ? "echo p95 over 50 ms"
                : r.EchoMedianMs is not <= 25 ? "echo median over 25 ms"
                : r.FirstPromptMs is not <= 3000 ? "first prompt over 3 s"
                : r.FirstPromptWarmMs is not <= 1500 ? "warm first prompt over 1.5 s"
                : r.MaxHostFrameGapMs is not <= 100 ? "a host frame gap over 100 ms"
                : r.MaxPageFrameGapMs is not <= 100 ? "a page frame gap over 100 ms"
                : r.CatDoneMs is not <= 5000 ? "the 5 MB print over 5 s"
                : r.NonOriginRequests is not 0 ? "a request outside the page's origin"
                : r.DroppedMessages is not 0 ? "a page message was dropped"
                : null;
        }
    }

    private static double Median(double[] sorted)
    {
        int middle = sorted.Length / 2;
        return Round(sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2);
    }

    private static double P95(double[] sorted) => Round(sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1]);

    /// <summary>Median and p95 of <paramref name="values"/> (sorted in place); nulls when empty.</summary>
    private static (double? Median, double? P95) Stats(double[] values)
    {
        if (values.Length == 0)
            return (null, null);
        Array.Sort(values);
        return (Median(values), P95(values));
    }

    private static double Ms(long start, long end) => Round(Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);

    private static double Round(double ms) => Math.Round(ms, 1);

    private void Step(string id)
    {
        lock (_gate)
            _result.Steps.Add(id);
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _finished, 1) == 1)
            return;
        Record(Check() ?? "the process ended before the run finished", Environment.ExitCode, "process-exit");
    }

    /// <summary><see cref="Record"/>, then exits with <paramref name="code"/>; only the first call (any thread).</summary>
    private void Finish(string? error, int code, string endedBy)
    {
        if (Interlocked.Exchange(ref _finished, 1) == 1)
            return;
        Record(error, code, endedBy);
        Environment.Exit(code);
    }

    /// <summary>Writes terminal-gate.json; a failed write is only traced. Any thread.</summary>
    private void Record(string? error, int code, string endedBy)
    {
        try
        {
            lock (_gate)
            {
                _result.Ok = error is null;
                _result.Error = error;
                _result.Exit = code;
                _result.EndedBy = endedBy;
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Histq: terminal-gate.json not written: {failure.GetType().Name}");
        }
    }

    /// <summary>One terminal: its view, its process and what its probe messages and output said.</summary>
    private sealed class Term(TerminalWebView view, PseudoConsoleProcess process)
    {
        private readonly ConcurrentQueue<double> _shellEchoes = new();
        private byte[] _tail = [];
        private volatile bool _scanning;
        private int _echoes;
        private long _hostSentinelAt;
        private long _inputAt;

        // The letter scan (UI thread arms, reader thread scans): under _letterGate.
        private readonly Lock _letterGate = new();
        private readonly List<double> _letterEchoes = [];
        private readonly List<double> _chunksBefore = [];
        private byte _letter;
        private long _letterAt;
        private int _chunks;
        private int _escape;

        public TerminalWebView View { get; } = view;
        public PseudoConsoleProcess Process { get; } = process;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Prompt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Sentinel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim Echoes { get; } = new(0);
        public long PromptAt { get; private set; }
        public double PromptMs { get; set; }
        public long SentinelAt { get; private set; }
        public double PageGap { get; private set; }
        public int PageFrames { get; private set; }

        /// <summary>When the sentinel's bytes reached the host (0: not yet); written by the reader thread.</summary>
        public long HostSentinelAt => Interlocked.Read(ref _hostSentinelAt);

        public bool Counting { get; set; }
        public int TypedLetters { get; private set; }

        /// <summary>While counting, a page input holding letters also arms the shell-echo clock at
        /// <paramref name="at"/> (UI thread, before the write).</summary>
        public void CountLetters(byte[] bytes, long at)
        {
            if (!Counting)
                return;
            int letters = bytes.Count(b => b is >= (byte)'a' and <= (byte)'z');
            TypedLetters += letters;
            if (letters > 0)
                Interlocked.Exchange(ref _inputAt, at);
            lock (_letterGate)
            {
                // One letter arms the letter scan; any other input (Esc's clear) disarms it.
                _letter = letters == 1 ? bytes.First(b => b is >= (byte)'a' and <= (byte)'z') : (byte)0;
                _letterAt = at;
                _chunks = 0;
                _escape = 0;
            }
        }

        /// <summary>The letter-echo samples (ms) and, per sample, the output chunks before the letter's.</summary>
        public (double[] Echoes, double[] ChunksBefore) LetterEchoes()
        {
            lock (_letterGate)
                return ([.. _letterEchoes], [.. _chunksBefore]);
        }

        /// <summary>Reader thread, while a letter is armed: the first chunk holding it outside escape sequences
        /// (CSI and OSC end in letters too) ends the sample; the scanner state carries across chunks.</summary>
        private void ScanLetter(ReadOnlySpan<byte> chunk, long now)
        {
            lock (_letterGate)
            {
                if (_letter == 0)
                    return;
                foreach (byte c in chunk)
                {
                    switch (_escape)
                    {
                        case 0 when c == 0x1b:
                            _escape = 1;
                            break;
                        case 0 when c == _letter:
                            _letterEchoes.Add(Stopwatch.GetElapsedTime(_letterAt, now).TotalMilliseconds);
                            _chunksBefore.Add(_chunks);
                            _letter = 0;
                            return;
                        case 0:
                            break;
                        case 1:
                            _escape = c == 0x5b ? 2 : c == 0x5d ? 3 : c is >= 0x20 and <= 0x2f ? 1 : 0;
                            break;
                        case 2:
                            if (c is >= 0x40 and <= 0x7e)
                                _escape = 0;
                            break;
                        case 3:
                            _escape = c == 0x07 ? 0 : c == 0x1b ? 4 : 3;
                            break;
                        default:
                            _escape = c == 0x5c ? 0 : 3;
                            break;
                    }
                }

                _chunks++;
            }
        }

        /// <summary>The shell-echo samples (ms) so far.</summary>
        public double[] ShellEchoes() => [.. _shellEchoes];

        public void ArmScan()
        {
            _tail = [];
            Interlocked.Exchange(ref _hostSentinelAt, 0);
            _scanning = true;
        }

        /// <summary>Reader thread: to the page, and the sentinel searched across chunk ends while armed.</summary>
        public void OnOutput(ReadOnlyMemory<byte> chunk)
        {
            long now = Stopwatch.GetTimestamp();
            if (Interlocked.Exchange(ref _inputAt, 0) is not 0 and var at)
                _shellEchoes.Enqueue(Stopwatch.GetElapsedTime(at, now).TotalMilliseconds);
            ScanLetter(chunk.Span, now);
            View.AppendOutput(chunk.Span);
            if (!_scanning)
                return;
            byte[] joined = [.. _tail, .. chunk.Span];
            if (joined.AsSpan().IndexOf(SentinelBytes) >= 0)
            {
                Interlocked.Exchange(ref _hostSentinelAt, Stopwatch.GetTimestamp());
                _scanning = false;
                return;
            }

            _tail = joined[Math.Max(0, joined.Length - (SentinelBytes.Length - 1))..];
        }

        /// <summary>A flat page probe message: prompt, echo {n} or sentinel {gap, frames}. UI thread.</summary>
        public void OnProbe(string json)
        {
            long now = Stopwatch.GetTimestamp();
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement m = document.RootElement;
            if (!m.TryGetProperty("kind", out JsonElement kind) || kind.ValueKind != JsonValueKind.String)
                return;
            switch (kind.GetString())
            {
                case "prompt" when PromptAt == 0:
                    PromptAt = now;
                    Prompt.TrySetResult();
                    break;
                case "echo" when m.TryGetProperty("n", out JsonElement n) && n.TryGetInt32(out int count) && count > _echoes:
                    Echoes.Release(count - _echoes);
                    _echoes = count;
                    break;
                case "sentinel" when SentinelAt == 0:
                    SentinelAt = now;
                    PageGap = m.TryGetProperty("gap", out JsonElement gap) && gap.TryGetDouble(out double g) ? g : 0;
                    PageFrames = m.TryGetProperty("frames", out JsonElement frames) && frames.TryGetInt32(out int f) ? f : 0;
                    Sentinel.TrySetResult();
                    break;
            }
        }
    }

    /// <summary>Probes\terminal-gate.json: measures stay null until measured.</summary>
    private sealed class TerminalProbe
    {
        public bool StateDirMode { get; set; }
        public bool Refused { get; set; }
        public string? Refusal { get; set; }
        public bool? Ok { get; set; }
        public string? Error { get; set; }
        public int? Exit { get; set; }
        public string? EndedBy { get; set; }
        public string? FailedStep { get; set; }
        public string? Shell { get; set; }
        public string? Renderer { get; set; }
        public int? Columns { get; set; }
        public int? Rows { get; set; }
        public double? FirstPromptMs { get; set; }
        public bool Warm { get; set; }
        public double? FirstPromptWarmMs { get; set; }
        public int? EchoSamples { get; set; }
        public int? EchoInputLetters { get; set; }
        public double? EchoMedianMs { get; set; }
        public double? EchoP95Ms { get; set; }
        public double? EchoMaxMs { get; set; }
        public double? HostShellEchoMedianMs { get; set; }
        public double? HostShellEchoP95Ms { get; set; }
        public double? HostLetterEchoMedianMs { get; set; }
        public double? HostLetterEchoP95Ms { get; set; }
        public double? HostChunksBeforeLetterMedian { get; set; }
        public int? HostLetterEchoSamples { get; set; }
        public EchoBreakdown? EchoBreakdown { get; set; }
        public List<string>? BreakdownHooks { get; set; }
        public double? PageFrameIntervalMs { get; set; }
        public double? CatDoneMs { get; set; }
        public double? CatHostSentinelMs { get; set; }
        public int? HostFrames { get; set; }
        public double? MaxHostFrameGapMs { get; set; }
        public int? PageFrames { get; set; }
        public double? MaxPageFrameGapMs { get; set; }
        public int? NonOriginRequests { get; set; }
        public int? DroppedMessages { get; set; }
        public int? ReplayInputDropped { get; set; }
        public int? Osc52 { get; set; }
        public int? ExitCode { get; set; }
        public bool Crash { get; set; }
        public List<string> Steps { get; set; } = [];
    }

    /// <summary>terminal-gate.json's <c>echoBreakdown</c>: each part over the samples that have both of its stamps.</summary>
    private sealed class EchoBreakdown
    {
        public double? KeyToPostMedianMs { get; set; }
        public double? KeyToPostP95Ms { get; set; }
        public double? RoundTripMedianMs { get; set; }
        public double? RoundTripP95Ms { get; set; }
        public double? ParseMedianMs { get; set; }
        public double? ParseP95Ms { get; set; }
        public double? FrameWaitMedianMs { get; set; }
        public double? FrameWaitP95Ms { get; set; }
        public double? WriteToParseMedianMs { get; set; }
        public double? FirstWriteToLetterWriteMedianMs { get; set; }
        public int? WriteToParseSamples { get; set; }
    }

    /// <summary>The page's <c>histqProbe.breakdown()</c>: per-sample parts (ms) and the frame burst's intervals.</summary>
    private sealed class PageBreakdown
    {
        public double[] KeyToPost { get; set; } = [];
        public double[] RoundTrip { get; set; } = [];
        public double[] Parse { get; set; } = [];
        public double[] FrameWait { get; set; } = [];
        public double[] WriteToParse { get; set; } = [];
        public double[] FirstToLetter { get; set; } = [];
        public double[] Intervals { get; set; } = [];
        public string[] Hooks { get; set; } = [];
    }
}
#endif
