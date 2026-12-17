#if HISTQ_QA
// QA builds `-HistqTerminalSpike <repoFolder>` (M10 task 1.4, gate T1): the ConPTY host and the terminal page measured
// in the main window, written to `<stateDir>\Probes\terminal-gate.json` and graded by
// `windows/scripts/qa-data.sh check-terminal-gate`. `-HistqTerminal <case>` (M10 task 3.5, gates T2 and T3): the real
// drawer's lifetime and isolation cases, written to `<stateDir>\Probes\terminal-<case>.json` and graded by
// `windows/scripts/qa-data.sh check-terminal`.
using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Histq.App.Editor;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.App.Terminal;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Histq.App;

/// <summary>
/// <c>-HistqTerminalSpike &lt;repoFolder&gt;</c> (QA builds, with <c>-HistqStateDir</c> only; refused otherwise, exit 2):
/// a probe panel over the first window holds two <see cref="TerminalWebView"/>s, each on its own
/// <see cref="PseudoConsoleProcess"/> running the login shell (<see cref="TerminalShell.Resolve"/> with no custom path),
/// or <c>-HistqTerminalShell &lt;cmd|powershell|pwsh&gt;</c>'s (<see cref="ResolveShell"/>; another value refused, exit
/// 2; a chosen shell not found fails the shell step), with <see cref="TerminalShell.Arguments"/>, in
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
    internal const string FixtureName = "terminal-5mb.txt";

    /// <summary>The fixture's last line (qa-data.sh fixtures; keep in sync). No space: ConPTY never splits it.</summary>
    internal const string Sentinel = "QA-TERMINAL-5MB-SENTINEL-7F3A9C";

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
            string fixture = FixturePath(_folder!, FixtureName)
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
        process.Start(shell, TerminalShell.Arguments(shell), _folder!, environment, columns, rows);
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
    internal static async Task<JsonElement> EvalAsync(TerminalWebView view, string expression)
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

    /// <summary>The shell for <c>-HistqTerminalShell</c>'s <paramref name="choice"/> (QA runs): <c>cmd</c>
    /// <c>%SystemRoot%\System32\cmd.exe</c>, <c>powershell</c> Windows PowerShell, <c>pwsh</c> the login shell when it is
    /// <c>pwsh.exe</c> (else null); without the flag the login shell (<see cref="TerminalShell.Resolve"/> with no custom
    /// path, as the drawer resolves it).</summary>
    internal static string? ResolveShell(string? choice)
    {
        string? login = TerminalShell.Resolve(
            "", File.Exists, Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("SystemRoot") ?? "",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)).Shell?.ExePath;
        return choice switch
        {
            "cmd" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            "powershell" => WindowsPowerShell(),
            "pwsh" => login is not null && Path.GetFileName(login).Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
                ? login
                : null,
            _ => login,
        };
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

    /// <summary>Fixture <paramref name="name"/>'s path relative to the shell's folder: in it, or in its parent; null when
    /// in neither.</summary>
    internal static string? FixturePath(string folder, string name)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(folder);
        if (File.Exists(Path.Combine(trimmed, name)))
            return name;
        return Path.GetDirectoryName(trimmed) is { } parent && File.Exists(Path.Combine(parent, name))
            ? @"..\" + name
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

    internal static double Ms(long start, long end) => Round(Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);

    internal static double Round(double ms) => Math.Round(ms, 1);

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

/// <summary>
/// <c>-HistqTerminal &lt;case&gt;</c> (M10 task 3.5, gates T2 and T3; QA builds, with <c>-HistqStateDir</c> only and
/// without <c>-HistqTerminalSpike</c>; refused otherwise, exit 2): on the front window's repo tab (opened with
/// <c>-HistqOpen &lt;repo&gt;</c>) the drawer opens as a click opens it (<see cref="WindowTerminals.Open"/>), then the
/// case runs; <c>&lt;stateDir&gt;\Probes\terminal-&lt;case&gt;.json</c> is graded by <c>qa-data.sh check-terminal
/// &lt;dir&gt; --case &lt;case&gt;</c>. <c>-HistqTerminalShell &lt;cmd|powershell|pwsh&gt;</c> first sets Settings ›
/// Terminal's shell to that exe (<see cref="QaTerminalRun.ResolveShell"/>); without it the drawer resolves the login
/// shell. Commands reach the shell through the page's xterm (<c>term.input</c> by DevTools Runtime.evaluate: the page's
/// input message, the host's replay gate); fixtures (<c>qa-data.sh fixtures</c>: terminal-5mb.txt, terminal-dsr.txt,
/// terminal-osc52.txt, terminal-osc8.txt) are printed by <c>type</c> or <c>Get-Content -Raw</c> from the repo folder or
/// its parent, so no shell has to emit ESC itself. Output is matched only as whole, unwrapped lines (never the typed
/// line). Every case records the positive control (<c>controlSeen</c>: the app's own environment holds the runner's
/// seeded mark, both askpass variables and the one-pair config list), the views' <c>nonOriginRequests</c> and
/// <c>droppedMessages</c>, the pages' <c>securitypolicyviolation</c> count (<c>cspViolations</c>, read before each page
/// goes) and the shell's file name. Cases:
/// <list type="bullet">
/// <item><c>env</c>: the tab's profile (its identity name must be <see cref="SeededProfileName"/>), whether
/// <c>git config user.name</c> printed it, and whether the shell lacks the seeded variables (its own yes/no line each,
/// PATH as the check's control; the seeded config pair through <c>git config --get</c>).</item>
/// <item><c>tab-close</c> / <c>window-close</c>: a second tab (a second window), a grandchild <c>ping -n 60</c>,
/// both processes' handles open and alive, the tab (window) closed as Ctrl+W (Close Window) does, then the time until
/// each handle is signalled (null after 5 s).</item>
/// <item><c>remount</c>: terminal-dsr.txt (a marker line and <c>ESC[6n</c>), the layout evicted by
/// <see cref="WindowTabs.KeptLayouts"/> other repo tabs (empty folders under the state dir), the tab shown again: the
/// replayed page shows the marker, no input reached the shell before the page's replay-done, at least one answer the
/// page made to a query in the replayed output was dropped (<c>replayInputDropped</c>), and a new command answers.
/// The fixture's own <c>ESC[6n</c> is answered by conhost and never reaches the ring (<c>dsrInRing</c> false), so the
/// dropped answer is to another query in the replayed output (its source is not pinned down); the gate is
/// <c>inputBeforeReplayDone</c> 0.</item>
/// <item><c>cat5mb-hidden</c>: the 5 MB print, another tab shown once it is under way, the sentinel in the session's
/// ring within 10 s with the reader never paused while hidden, then drawn in the page after the tab shows again.</item>
/// <item><c>osc52</c>: a known clipboard text, terminal-osc52.txt, the page's OSC 52 count (the sequence reached
/// xterm's handler, which refuses it) and the clipboard unchanged. The page is not focused first: the case grades the
/// handler's refusal, not a focused page's write. It ends by clearing the system clipboard (QA machines only).</item>
/// <item><c>osc8</c>: terminal-osc8.txt's <c>file:</c>, <c>javascript:</c> and <c>https://example.invalid/</c> links
/// Ctrl+clicked by DevTools mouse events; <see cref="BrowserLaunch.RecordOnly"/> must have taken only the https one
/// (<c>linksRecorded</c> 1, <c>webLinkRecorded</c>). Record-only never launches, so <c>browserLaunched</c> 0 only
/// shows that the record-only mode held through the case.</item>
/// <item><c>cat5mb</c>: gate T1's 5 MB numbers in the drawer (catDoneMs, host and page frame gaps).</item>
/// <item><c>keys</c> (M10 task 4.4): a second (Welcome) tab; from the graph focused, Ctrl+`'s root route (the root
/// <c>PreviewKeyDown</c>'s branch: skipped while a terminal page has the focus, else
/// <see cref="Accelerators.Run"/>'s ToggleTerminal; a key event cannot be raised here) shows and starts the drawer, and
/// the terminal takes the focus (XAML and the page's textarea); DevTools Ctrl+` in the page hides it once (one
/// <c>toggle-terminal</c> shortcut, one state change) and the focus goes back to the graph; from the file editor's text
/// focused (a root-level file of the repo opened as Edit File opens it) the root route shows it again and the terminal
/// takes the focus; DevTools Ctrl+W, Ctrl+T and Ctrl+N reach the shell as input (0x17, 0x14, 0x0E) with the window's
/// tabs, selection and windows unchanged; DevTools Ctrl+Tab switches to the second tab once.</item>
/// <item><c>new-tab</c> (4.4; Settings › Terminal "Open terminal with each new tab" seeded on, a session.json with
/// another repo tab seeded): the <c>-HistqOpen</c> folder's tab (<see cref="WindowManager.OpenRepo"/>) shows the drawer
/// pending, no shell; every restored tab shows none; then the placeholder's start opens a shell.</item>
/// <item><c>buttons</c> (4.4): the command bar's Terminal toggle (its automation toggle, the click path) and View ›
/// Show / Hide Terminal (its automation invoke, the item refreshed as the menu opens): titles and the check follow a
/// pending, started and hidden drawer; both greyed on a Welcome tab.</item>
/// <item><c>paste</c> (4.4, with <c>-HistqTerminalShell cmd</c>; the 9f04711 guard): with the clipboard empty, a
/// synthetic <c>paste</c> (text with <c>ESC[201~</c>) and <c>drop</c> at xterm's textarea are stopped (no input, one
/// paste request); then a clipboard text with <c>ESC[201~</c> pasted by DevTools Ctrl+V (the host's paste) reaches the
/// shell without its ESC (input and ring).</item>
/// <item><c>settings</c> (M10 task 5.4's probe): with the drawer's shell running, Settings opens at Terminal
/// (<see cref="WindowManager.OpenSettings"/>): <c>paneSameFrame</c> the first host frame after the open call shows
/// Terminal selected with its page or the window's skeleton (the UI rule's placeholder in the same frame; the window
/// builds a pane on a later turn, so <c>paneAtFirstFrame</c>, the built pane already in that frame, and
/// <c>openToFirstFrameMs</c> are INFO); <c>openToPaneFrameMs</c> from the open call to the first frame with the built
/// pane, <c>rowsAtPaneFrame</c> its rows showing their values in that frame (not waiting for the font list;
/// <c>selectedInCall</c> and <c>fontsAtPaneFrame</c> INFO); <c>fontCount</c> once the installed fonts are listed;
/// then, Settings closed (so it never covers the page), a font, a size, a cursor and bold text set as the pane saves
/// them (<see cref="WindowManager.SetPreference"/>) each reach the page's xterm options (<c>fontReached</c>,
/// <c>sizeReached</c>, <c>cursorReached</c>, <c>boldReached</c>; DevTools Runtime.evaluate), the new size changes the
/// grid (<c>gridResizedWithSize</c>), all four still hold at the end (<c>optionsKept</c>: a change never resets
/// another), and the shell and page are the same (<c>samePid</c>, <c>sameView</c>: never restarted or
/// reloaded).</item>
/// </list>
/// Only booleans, counts, timings and the shell's file name are written: never typed text, output, environment values,
/// clipboard contents or file names. Exit 0 when every check holds, 1 otherwise, 3 on the watchdog.
/// </summary>
internal sealed class QaTerminalCaseRun
{
    /// <summary>The identity name of the profile the runner seeds as the default (qa-data.sh's 3.5 notes).</summary>
    internal const string SeededProfileName = "Histq QA M10 Terminal";

    private const string Flag = "-HistqTerminal";
    private const string ShellFlag = "-HistqTerminalShell";
    private const string SpikeFlag = "-HistqTerminalSpike";
    private const string OpenFlag = "-HistqOpen";
    private const string GitExe = @"C:\Program Files\Git\cmd\git.exe";
    private const string ConfigKey = "histq.qamark";
    private const string DsrFixture = "terminal-dsr.txt";
    private const string Osc52Fixture = "terminal-osc52.txt";
    private const string Osc8Fixture = "terminal-osc8.txt";

    /// <summary>The fixtures' marker lines (qa-data.sh fixtures; keep in sync).</summary>
    private const string ReplayMark = "QA-TERMINAL-REPLAY-MARK-5B21";
    private const string Osc52Done = "QA-TERMINAL-OSC52-DONE";
    private const string Osc8Done = "QA-TERMINAL-OSC8-DONE";
    private const string WebLinkUri = "https://example.invalid/";
    private const string Answer = "histq-answer";
    private const string Done = "histq-done";
    private const int CtrlModifier = 2;
    private const long EditorFileLimit = 64 * 1024;

    /// <summary>The paste case's clipboard text: an ESC[201~ that would end bracketed paste early.</summary>
    private const string PasteText = "histq-paste-x\e[201~y";
    private const int PrintStartedBytes = 64 * 1024;

    private static readonly string[] s_cases =
        ["env", "tab-close", "window-close", "remount", "cat5mb-hidden", "osc52", "osc8", "cat5mb", "keys", "new-tab",
         "buttons", "paste", "settings"];

    /// <summary>terminal-osc8.txt's link labels (no URL text, so only the OSC 8 link can fire): file, javascript,
    /// https.</summary>
    private static readonly string[] s_linkLabels = ["histq-link-file", "histq-link-js", "histq-link-web"];

    /// <summary>What the env case asks the shell, by index (the yes/no lines' number); 0 is the check's control.</summary>
    private static readonly string[] s_shellVariables = ["PATH", "HISTQ_QA_ENV_MARK", "GIT_ASKPASS", "SSH_ASKPASS"];

    private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TabLimit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OutputLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RingLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CatLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GoneLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan EscapeWait = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Hover = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan FocusLimit = TimeSpan.FromSeconds(5);

    private static readonly byte[] SentinelBytes = Encoding.ASCII.GetBytes(QaTerminalRun.Sentinel);

    /// <summary>The paste text as typed with its ESC (must never reach the shell), and without it (what must).</summary>
    private static readonly byte[] PasteBytes = Encoding.ASCII.GetBytes(PasteText);
    private static readonly byte[] FilteredPasteBytes =
        Encoding.ASCII.GetBytes(PasteText.Replace("\e", string.Empty, StringComparison.Ordinal));

    /// <summary>The page hook (installed by every query when missing: a reload or a new page drops it). Rows count only
    /// as whole lines: not part of a wrapped line, so a typed command never matches.</summary>
    private const string HookScript = """
        (() => {
          const t = globalThis.histqTerminal;
          const term = t && t.term;
          if (!term) return 'no-term';
          if (globalThis.histqCase) return 'ok';
          const SENTINEL = %SENTINEL%;
          const post = (m) => window.chrome.webview.postMessage(Object.assign({ type: 'probe' }, m));
          const buf = () => term.buffer.active;
          const line = (r) => buf().getLine(r);
          const text = (r) => { const l = line(r); return l ? l.translateToString(true) : ''; };
          const whole = (r) => { const l = line(r); const n = line(r + 1); return !!l && !l.isWrapped && !(n && n.isWrapped); };
          const rows = (s) => { const out = []; for (let r = 0; r < buf().length; r++) if (whole(r) && text(r).trim() === s) out.push(r); return out; };
          const cursorRow = () => buf().baseY + buf().cursorY;
          const w = { on: false, seen: false, frames: 0, gap: 0, last: 0 };
          const frame = (ts) => {
            if (!w.on) return;
            if (w.frames > 0) w.gap = Math.max(w.gap, ts - w.last);
            w.last = ts;
            w.frames++;
            requestAnimationFrame(frame);
          };
          term.onWriteParsed(() => {
            if (!w.on || w.seen) return;
            const end = cursorRow();
            for (let r = Math.max(0, end - 8); r <= end; r++) {
              if (!text(r).includes(SENTINEL)) continue;
              w.seen = true;
              requestAnimationFrame(() => { w.on = false; post({ kind: 'sentinel', gap: w.gap, frames: w.frames }); });
              return;
            }
          });
          globalThis.histqCase = {
            type(s) { term.input(s, true); return 'ok'; },
            prompt() { return text(cursorRow()).slice(0, buf().cursorX).trimEnd().endsWith('>'); },
            count(s) { return rows(s).length; },
            has(s) { for (let r = 0; r < buf().length; r++) if (text(r).includes(s)) return true; return false; },
            after(s) {
              const found = rows(s);
              if (!found.length) return null;
              const r = found[found.length - 1] + 1;
              return r < buf().length ? text(r).trim() : null;
            },
            point(s) {
              const found = rows(s);
              if (!found.length) return null;
              const r = found[found.length - 1];
              const y = r - buf().viewportY;
              const col = text(r).indexOf(s);
              const screen = term.element && term.element.querySelector('.xterm-screen');
              if (!screen || y < 0 || y >= term.rows || col < 0) return null;
              const box = screen.getBoundingClientRect();
              const cw = box.width / term.cols;
              const ch = box.height / term.rows;
              return JSON.stringify({ x: box.left + (col + 2.5) * cw, y: box.top + (y + 0.5) * ch });
            },
            watchSentinel() { w.on = true; w.seen = false; w.frames = 0; w.gap = 0; requestAnimationFrame(frame); return 'ok'; },
            focus() { term.focus(); return 'ok'; },
            osc52() { return t.counters.osc52; },
            renderer() { return t.counters.renderer; },
            active() { return !!term.textarea && document.activeElement === term.textarea; },
            // A synthetic paste and drop at xterm's textarea, each with text holding ESC[201~: true when the page
            // stopped it (dispatchEvent false: its default was prevented).
            synthPaste() {
              const data = new DataTransfer();
              data.setData('text/plain', 'a\u001b[201~b');
              return !term.textarea.dispatchEvent(
                new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
            },
            synthDrop() {
              const data = new DataTransfer();
              data.setData('text/plain', 'a\u001b[201~b');
              return !term.textarea.dispatchEvent(
                new DragEvent('drop', { dataTransfer: data, bubbles: true, cancelable: true }));
            },
          };
          return 'ok';
        })()
        """;

    private static readonly string Hook =
        HookScript.Replace("%SENTINEL%", JsonSerializer.Serialize(QaTerminalRun.Sentinel), StringComparison.Ordinal);

    private readonly string? _case;

    /// <summary><c>-HistqTerminalShell</c>'s value: null without the flag, empty when it has no value.</summary>
    private readonly string? _shellChoice;
    private readonly bool _withSpike;

    /// <summary><c>-HistqOpen</c>'s folder (the new-tab case's opened tab); null without it.</summary>
    private readonly string? _openFolder;
    private readonly CaseProbe _result = new();
    private readonly Lock _gate = new();
    private readonly HashSet<TerminalWebView> _views = [];
    private readonly List<Process> _processes = [];
    private string _file = string.Empty;
    private string _stateRoot = string.Empty;
    private string _step = "load";
    private int _finished;
    private bool _cspUnread;
    private long _pauses;
    private volatile bool _paused;
    private long _lastHostFrame;
    private long _maxHostGap;
    private int _hostFrames;

    private QaTerminalCaseRun(string? testCase, string? shellChoice, bool withSpike, string? openFolder)
    {
        _case = testCase;
        _shellChoice = shellChoice;
        _withSpike = withSpike;
        _openFolder = openFolder;
    }

    private enum Dialect
    {
        Cmd,
        PowerShell,
    }

    /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqTerminal</c>.</summary>
    public static QaTerminalCaseRun? Read(IReadOnlyList<string> arguments)
    {
        if (!arguments.Contains(Flag, StringComparer.Ordinal))
            return null;
        var flags = new LaunchFlags(arguments);
        return new QaTerminalCaseRun(
            QaFlags.NonEmpty(flags.String(Flag)),
            arguments.Contains(ShellFlag, StringComparer.Ordinal) ? flags.String(ShellFlag) ?? string.Empty : null,
            arguments.Contains(SpikeFlag, StringComparer.Ordinal),
            QaFlags.NonEmpty(flags.String(OpenFlag)));
    }

    /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
    public void Start(WindowManager windows, Task ready, StatePaths paths)
    {
        bool known = _case is not null && s_cases.Contains(_case, StringComparer.Ordinal);
        _stateRoot = paths.Root;
        _file = Path.Combine(paths.Root, "Probes", known ? $"terminal-{_case}.json" : "terminal-refused.json");
        lock (_gate)
        {
            _result.StateDirMode = paths.IsStateDirMode;
            _result.Case = known ? _case : null;
            _result.ShellChoice = _shellChoice is null or "cmd" or "powershell" or "pwsh" ? _shellChoice : null;
        }

        string? refusal = !paths.IsStateDirMode
            ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the terminal cases run only in state-dir runs"
            : !known
                ? $"refused: {Flag} takes {string.Join(", ", s_cases)}"
                : _withSpike
                    ? $"refused: {Flag} runs without {SpikeFlag}"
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
        try
        {
            // Resumes on the UI thread, as every await below.
            await ready;
            await windows.QaSettleAsync(SettleLimit);
            // The VM has internet: a link the probe clicks is only recorded.
            BrowserLaunch.RecordOnly = true;

            _step = "control";
            (bool seen, int parts) = Control();
            lock (_gate)
            {
                _result.ControlSeen = seen;
                _result.ControlParts = parts;
            }

            Step("control");

            _step = "tab";
            (MainWindow window, Guid tabId) = await RepoTabAsync(windows);
            Step("tab");

            _step = "shell";
            if (_shellChoice is not null)
            {
                string exe = QaTerminalRun.ResolveShell(_shellChoice) is { } found && Path.IsPathFullyQualified(found)
                    && File.Exists(found)
                        ? found
                        : throw new StepFailed("the chosen shell was not found");
                await windows.SetPreference(PrefKey.TerminalShell, exe);
            }

            Step("shell");

            await (_case switch
            {
                "env" => EnvAsync(window, tabId),
                "tab-close" => CloseAsync(windows, window, tabId, closeWindow: false),
                "window-close" => CloseAsync(windows, window, tabId, closeWindow: true),
                "remount" => RemountAsync(window, tabId),
                "cat5mb-hidden" => HiddenPrintAsync(window, tabId),
                "osc52" => Osc52Async(window, tabId),
                "osc8" => Osc8Async(window, tabId),
                "keys" => KeysAsync(window, tabId),
                "new-tab" => NewTabAsync(windows),
                "buttons" => ButtonsAsync(window, tabId),
                "paste" => PasteAsync(window, tabId),
                "settings" => SettingsAsync(windows, window, tabId),
                _ => PrintAsync(window, tabId),
            });
        }
        catch (Exception error)
        {
            failure = error is StepFailed or TimeoutException
                ? $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}"
                : $"{_step}: {error.GetType().Name}";
            lock (_gate)
                _result.FailedStep = _step;
        }

        CompositionTarget.Rendering -= OnHostFrame;
        lock (_gate)
        {
            _result.Views = _views.Count;
            _result.NonOriginRequests = _views.Sum(view => view.NonOriginRequests);
            _result.DroppedMessages = _views.Sum(view => view.DroppedMessages);
            var reasons = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach ((string reason, int count) in _views.SelectMany(view => view.QaDroppedReasons))
                reasons[reason] = reasons.GetValueOrDefault(reason) + count;
            _result.DroppedReasons = reasons;
            if (_cspUnread)
                _result.CspViolations = null;
        }

        _processes.ForEach(process => process.Dispose());
        failure ??= Check();
        windows.QaQuit();
        await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
    }

    // The cases.

    /// <summary>The profile, <c>git config user.name</c>, and the seeded variables' absence in the shell.</summary>
    private async Task EnvAsync(MainWindow window, Guid tabId)
    {
        Opened opened = await OpenAsync(window, tabId);
        TerminalWebView view = opened.View;

        _step = "profile";
        RepoTabSession repo = window.SessionOf(tabId) ?? throw new StepFailed("the tab's session is gone");
        await WaitAsync(repo.ProfileResolved, StartLimit, "the tab's profile was not resolved");
        string? name = repo.CurrentProfile?.Identity.Name.Trim();
        lock (_gate)
        {
            _result.ProfileBound = !string.IsNullOrEmpty(name);
            _result.ProfileIsSeeded = string.Equals(name, SeededProfileName, StringComparison.Ordinal);
        }

        Step("profile");

        _step = "name";
        bool cmd = opened.Dialect == Dialect.Cmd;
        string git = cmd ? $"\"{GitExe}\"" : $"& '{GitExe}'";
        string and = cmd ? " & " : "; ";
        await CommandAsync(view, $"echo histq-b{and}{git} config user.name{and}echo histq-e");
        if (!await UntilAsync(view, "histqCase.count('histq-e') >= 1", OutputLimit))
            throw new TimeoutException("the name command did not finish");
        JsonElement printed = await QueryAsync(view, "histqCase.after('histq-b')");
        lock (_gate)
        {
            _result.NameMatchesProfile = !string.IsNullOrEmpty(name) && printed.ValueKind == JsonValueKind.String
                && string.Equals(printed.GetString(), name, StringComparison.Ordinal);
        }

        Step("name");

        _step = "absence";
        await PromptAsync(view);
        await CommandAsync(view, AbsenceCommand(opened.Dialect));
        if (!await UntilAsync(view, $"histqCase.count('{Done}') >= 1", OutputLimit))
            throw new TimeoutException("the absence command did not finish");
        var has = new bool?[s_shellVariables.Length + 1];
        for (int i = 0; i < has.Length; i++)
        {
            bool yes = IntOf(await QueryAsync(view, $"histqCase.count('histq-has-{i}')")) > 0;
            bool no = IntOf(await QueryAsync(view, $"histqCase.count('histq-no-{i}')")) > 0;
            has[i] = yes == no ? null : yes;
        }

        lock (_gate)
        {
            _result.ShellSeesPath = has[0];
            _result.AbsentMark = !has[1];
            _result.AbsentGitHelper = !has[2];
            _result.AbsentSshHelper = !has[3];
            _result.AbsentConfigPair = !has[4];
        }

        await CollectCspAsync(view);
        Step("absence");
    }

    /// <summary>One line per variable (index i: <c>histq-has-i</c> or <c>histq-no-i</c>), then whether git sees the
    /// seeded config pair (index 4), then <see cref="Done"/>.</summary>
    private static string AbsenceCommand(Dialect dialect)
    {
        int pair = s_shellVariables.Length;
        if (dialect == Dialect.Cmd)
        {
            IEnumerable<string> checks = s_shellVariables.Select((name, i) =>
                $"(if defined {name} (echo histq-has-{i}) else (echo histq-no-{i}))");
            return string.Join(" & ", checks.Append(
                $"(\"{GitExe}\" config --get {ConfigKey} >nul 2>nul && echo histq-has-{pair} || echo histq-no-{pair})")
                .Append($"echo {Done}"));
        }

        IEnumerable<string> tests = s_shellVariables.Select((name, i) =>
            $"if (Test-Path Env:{name}) {{'histq-has-{i}'}} else {{'histq-no-{i}'}}");
        return string.Join("; ", tests.Append($"& '{GitExe}' config --get {ConfigKey} | Out-Null")
            .Append($"if ($LASTEXITCODE -eq 0) {{'histq-has-{pair}'}} else {{'histq-no-{pair}'}}")
            .Append($"'{Done}'"));
    }

    /// <summary>tab-close / window-close: a grandchild, both handles alive, the close, both handles signalled.</summary>
    private async Task CloseAsync(WindowManager windows, MainWindow window, Guid tabId, bool closeWindow)
    {
        _step = "setup";
        if (closeWindow)
        {
            windows.NewWindow(window);
            windows.Show(window);
            lock (_gate)
                _result.SecondWindow = windows.Windows.Count >= 2 && windows.Windows.Contains(window);
        }
        else
        {
            window.Apply(model => model.OpenTab(null));
            window.Apply(model => model.SelectTab(tabId));
            lock (_gate)
                _result.SecondTab = window.Tabs.Tabs.Count >= 2;
        }

        if (window.Tabs.SelectedTabId != tabId)
            throw new StepFailed("the probe's tab is not selected");
        Step("setup");

        Opened opened = await OpenAsync(window, tabId);

        _step = "grandchild";
        Process shell = Track(Process.GetProcessById(opened.Session.ProcessId));
        _ = shell.SafeHandle;
        await CommandAsync(opened.View, "ping -n 60 127.0.0.1");
        Process ping = Track(await GrandchildAsync(shell)
                             ?? throw new TimeoutException("no ping process of the shell was found"));
        _ = ping.SafeHandle;
        lock (_gate)
        {
            _result.ShellAliveBeforeClose = !shell.HasExited;
            _result.GrandchildAliveBeforeClose = !ping.HasExited;
        }

        Step("grandchild");

        _step = "close";
        await CollectCspAsync(opened.View);
        long at = Stopwatch.GetTimestamp();
        Task<double?> shellGone = GoneAsync(shell, at);
        Task<double?> pingGone = GoneAsync(ping, at);
        bool closed;
        if (closeWindow)
        {
            closed = await windows.TryCloseWindowAsync(window);
        }
        else
        {
            await windows.CloseTabsAsync(window, [tabId], model => model.CloseTab(tabId));
            closed = !window.Tabs.Tabs.Any(tab => tab.Id == tabId);
        }

        double? shellMs = await shellGone;
        double? pingMs = await pingGone;
        lock (_gate)
        {
            _result.Closed = closed;
            _result.ShellGoneMs = shellMs;
            _result.GrandchildGoneMs = pingMs;
        }

        Step("close");
    }

    /// <summary>The marker and DSR printed, the layout evicted and shown again: the replay, its input gate and a new
    /// command.</summary>
    private async Task RemountAsync(MainWindow window, Guid tabId)
    {
        Opened opened = await OpenAsync(window, tabId);

        _step = "mark";
        await CommandAsync(opened.View, PrintCommand(opened.Dialect, Fixture(opened.Session, DsrFixture)));
        bool shown = await UntilAsync(opened.View, $"histqCase.has('{ReplayMark}')", OutputLimit);
        lock (_gate)
        {
            _result.MarkerShownLive = shown;
            _result.DsrInRing = opened.Session.QaRingContains("\e[6n"u8);
        }

        if (!shown)
            throw new TimeoutException("the marker was not drawn");
        await Task.Delay(Settle);
        // The live page's answer to the DSR went to the shell as typed text: cleared.
        await ClearLineAsync(opened.View);
        Step("mark");

        _step = "evict";
        await CollectCspAsync(opened.View);
        string root = Path.Combine(_stateRoot, "TerminalEvict");
        for (int i = 1; window.QaContentHost.MenuHostOf(tabId) is not null && i <= WindowTabs.KeptLayouts + 2; i++)
        {
            string folder = Path.Combine(root, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(folder);
            window.Apply(model => model.OpenTab(folder));
        }

        bool evicted = window.QaContentHost.MenuHostOf(tabId) is null;
        lock (_gate)
        {
            _result.Evicted = evicted;
            _result.ShellSurvivedUnmount = ReferenceEquals(window.Terminals.StateOf(tabId).Session, opened.Session)
                && !opened.Session.IsEnded;
        }

        if (!evicted)
            throw new StepFailed("the tab's layout was not unmounted");
        Step("evict");

        _step = "remount";
        window.Apply(model => model.SelectTab(tabId));
        // In the call that mounted it: the new page cannot be ready yet.
        TerminalWebView view = window.QaContentHost.MenuHostOf(tabId) is RepoLayoutView { Terminal.View: { } made }
            ? made
            : throw new StepFailed("the remounted drawer has no page");
        _views.Add(view);
        bool beforeReady = !view.IsReady && !view.IsReplayDone;
        int inputBefore = 0;
        bool replayDone = false;
        var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.Input += bytes =>
        {
            if (!replayDone)
                inputBefore += bytes.Length;
        };
        view.ReplayDone += () =>
        {
            replayDone = true;
            replayed.TrySetResult();
        };
        await WaitAsync(replayed.Task, StartLimit, "the replay did not end");
        bool replayedMark = await UntilAsync(view, $"histqCase.has('{ReplayMark}')", OutputLimit);
        lock (_gate)
        {
            _result.SubscribedBeforeReady = beforeReady;
            _result.InputBeforeReplayDone = inputBefore;
            _result.ReplayInputDropped = view.ReplayInputDropped;
            _result.MarkerReplayed = replayedMark;
        }

        Step("remount");

        _step = "answer";
        await ClearLineAsync(view);
        await CommandAsync(view, "echo " + Answer);
        bool answered = await UntilAsync(view, $"histqCase.count('{Answer}') >= 1", OutputLimit);
        lock (_gate)
            _result.AnsweredAfterRemount = answered;
        await CollectCspAsync(view);
        Step("answer");
    }

    /// <summary>The 5 MB print while another tab shows: the ring, the reader, then the page after the switch back.</summary>
    private async Task HiddenPrintAsync(MainWindow window, Guid tabId)
    {
        _step = "setup";
        window.Apply(model => model.OpenTab(null));
        Guid other = window.Tabs.SelectedTabId ?? throw new StepFailed("no second tab");
        window.Apply(model => model.SelectTab(tabId));
        lock (_gate)
            _result.SecondTab = other != tabId && window.Tabs.SelectedTabId == tabId;
        Step("setup");

        Opened opened = await OpenAsync(window, tabId);
        TerminalSession session = opened.Session;
        TerminalWebView view = opened.View;

        _step = "print";
        WatchPauses(view);
        await TypeAsync(view, PrintCommand(opened.Dialect, Fixture(session, QaTerminalRun.FixtureName)));
        await Task.Delay(Pace);
        long before = session.TotalBytes;
        long start = Stopwatch.GetTimestamp();
        await TypeAsync(view, "\r");
        while (session.TotalBytes - before < PrintStartedBytes)
        {
            if (Stopwatch.GetElapsedTime(start) > StartLimit)
                throw new TimeoutException("the print did not start");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }

        Step("print");

        _step = "hide";
        window.Apply(model => model.SelectTab(other));
        long pausesAtHide = Interlocked.Read(ref _pauses);
        lock (_gate)
        {
            _result.SwitchedBeforeEnd = !session.QaRingContains(SentinelBytes);
            _result.PausedAfterHide = _paused;
        }

        Step("hide");

        _step = "ring";
        double? ringMs = null;
        bool hidden = false;
        while (Stopwatch.GetElapsedTime(start) < RingLimit)
        {
            if (session.QaRingContains(SentinelBytes))
            {
                ringMs = QaTerminalRun.Ms(start, Stopwatch.GetTimestamp());
                hidden = !session.IsShown && window.Tabs.SelectedTabId == other;
                break;
            }

            await Task.Delay(Poll);
        }

        lock (_gate)
        {
            _result.RingSentinelMs = ringMs;
            _result.HiddenUntilSentinel = hidden;
            _result.PausesWhileHidden = (int)(Interlocked.Read(ref _pauses) - pausesAtHide);
        }

        if (ringMs is null)
            throw new TimeoutException("the sentinel did not reach the ring within 10 s");
        Step("ring");

        _step = "show";
        await CollectCspAsync(view);
        window.Apply(model => model.SelectTab(tabId));
        bool drawn = await UntilAsync(
            view, "histqCase.has(" + JsonSerializer.Serialize(QaTerminalRun.Sentinel) + ")", OutputLimit);
        lock (_gate)
            _result.SentinelDrawnAfterShow = drawn;
        await CollectCspAsync(view);
        Step("show");
    }

    /// <summary>OSC 52 printed with a known clipboard text: the page's count and the clipboard after.</summary>
    private async Task Osc52Async(MainWindow window, Guid tabId)
    {
        Opened opened = await OpenAsync(window, tabId);

        _step = "clipboard";
        string known = "histq-qa-clipboard-" + Guid.NewGuid().ToString("N");
        var package = new DataPackage();
        package.SetText(known);
        Clipboard.SetContent(package);
        bool set = string.Equals(await ReadClipboardAsync(), known, StringComparison.Ordinal);
        lock (_gate)
            _result.ClipboardSet = set;
        Step("clipboard");

        _step = "osc52";
        await CommandAsync(opened.View, PrintCommand(opened.Dialect, Fixture(opened.Session, Osc52Fixture)));
        if (!await UntilAsync(opened.View, $"histqCase.count('{Osc52Done}') >= 1", OutputLimit))
            throw new TimeoutException("the OSC 52 fixture was not drawn");
        await Task.Delay(Settle);
        int hits = IntOf(await QueryAsync(opened.View, "histqCase.osc52()"));
        bool unchanged = string.Equals(await ReadClipboardAsync(), known, StringComparison.Ordinal);
        lock (_gate)
        {
            _result.Osc52Hits = hits >= 0 ? hits : null;
            _result.Osc52InRing = opened.Session.QaRingContains("\e]52;"u8);
            _result.ClipboardUnchanged = unchanged;
        }

        try
        {
            Clipboard.Clear();
        }
        catch (COMException)
        {
            // Another process holds the clipboard: the probe's text stays.
        }

        await CollectCspAsync(opened.View);
        Step("osc52");
    }

    /// <summary>The three OSC 8 links Ctrl+clicked: only the https one may reach the browser launch.</summary>
    private async Task Osc8Async(MainWindow window, Guid tabId)
    {
        Opened opened = await OpenAsync(window, tabId);
        TerminalWebView view = opened.View;

        _step = "osc8";
        int recorded = BrowserLaunch.Recorded.Count;
        int launched = BrowserLaunch.Launched;
        await CommandAsync(view, PrintCommand(opened.Dialect, Fixture(opened.Session, Osc8Fixture)));
        if (!await UntilAsync(view, $"histqCase.count('{Osc8Done}') >= 1", OutputLimit))
            throw new TimeoutException("the OSC 8 fixture was not drawn");
        await FocusAsync(view);
        int found = 0;
        foreach (string label in s_linkLabels)
        {
            JsonElement point = await QueryAsync(view, $"histqCase.point('{label}')");
            if (point.ValueKind != JsonValueKind.String
                || JsonSerializer.Deserialize<ClickPoint>(point.GetString()!, QaFlags.JsonOptions) is not { } at)
            {
                continue;
            }

            found++;
            await MouseAsync(view, "mouseMoved", at, 0);
            await Task.Delay(Hover);
            await MouseAsync(view, "mousePressed", at, CtrlModifier);
            await MouseAsync(view, "mouseReleased", at, CtrlModifier);
            await Task.Delay(Hover);
            await MouseAsync(view, "mouseMoved", new ClickPoint(1, 1), 0);
        }

        await Task.Delay(Settle);
        List<string> links = [.. BrowserLaunch.Recorded.Skip(recorded)];
        lock (_gate)
        {
            _result.LinksFound = found;
            _result.LinksRecorded = links.Count;
            _result.WebLinkRecorded = links.Count == 1 && string.Equals(links[0], WebLinkUri, StringComparison.Ordinal);
            _result.BrowserLaunched = BrowserLaunch.Launched - launched;
        }

        await CollectCspAsync(view);
        Step("osc8");
    }

    /// <summary>Gate T1's 5 MB print in the drawer: from Enter to the page's frame after the sentinel line, with the host
    /// and page frame gaps meanwhile.</summary>
    private async Task PrintAsync(MainWindow window, Guid tabId)
    {
        Opened opened = await OpenAsync(window, tabId);
        TerminalWebView view = opened.View;

        _step = "cat";
        var sentinel = new TaskCompletionSource<(long At, double Gap, int Frames)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        view.QaProbe += json => OnSentinel(json, sentinel);
        if (!IsOk(await QueryAsync(view, "histqCase.watchSentinel()")))
            throw new StepFailed("the page hook did not install");
        await TypeAsync(view, PrintCommand(opened.Dialect, Fixture(opened.Session, QaTerminalRun.FixtureName)));
        await Task.Delay(Pace);
        _lastHostFrame = 0;
        _maxHostGap = 0;
        _hostFrames = 0;
        CompositionTarget.Rendering += OnHostFrame;
        long start = Stopwatch.GetTimestamp();
        (long At, double Gap, int Frames) drawn;
        try
        {
            await TypeAsync(view, "\r");
            drawn = await WaitAsync(sentinel.Task, CatLimit, "the sentinel line was not drawn");
        }
        finally
        {
            CompositionTarget.Rendering -= OnHostFrame;
        }

        JsonElement renderer = await QueryAsync(view, "histqCase.renderer()");
        lock (_gate)
        {
            _result.CatDoneMs = QaTerminalRun.Ms(start, drawn.At);
            _result.HostFrames = _hostFrames;
            _result.MaxHostFrameGapMs = _hostFrames >= 2
                ? QaTerminalRun.Round(Stopwatch.GetElapsedTime(0, _maxHostGap).TotalMilliseconds)
                : null;
            _result.PageFrames = drawn.Frames;
            _result.MaxPageFrameGapMs = drawn.Frames >= 2 ? QaTerminalRun.Round(drawn.Gap) : null;
            _result.Renderer = renderer.ValueKind == JsonValueKind.String ? renderer.GetString() : null;
            _result.Columns = view.Columns;
            _result.Rows = view.Rows;
        }

        await CollectCspAsync(view);
        Step("cat");
    }

    /// <summary>keys: Ctrl+`'s root route from the graph and the file editor, then the page's keys from the terminal
    /// (DevTools key events: the page's own handler, not the WebView2 accelerator path real keys take).</summary>
    private async Task KeysAsync(MainWindow window, Guid tabId)
    {
        _step = "setup";
        // Written first, so a failed step still leaves editorChecked (graded as required) and the runner's verdict
        // fails the run: true asks for the editor rows, which stay null until the editor step.
        string folder = window.Tabs.Tabs.FirstOrDefault(tab => tab.Id == tabId)?.Path
                        ?? throw new StepFailed("the repo tab has no folder");
        string? file = EditorFile(folder);
        lock (_gate)
            _result.EditorChecked = file is not null;
        // The layout before the round trip, only to tell in a failure whether the switch back mounted a new one.
        var before = window.QaContentHost.MenuHostOf(tabId) as RepoLayoutView;
        window.Apply(model => model.OpenTab(null));
        Guid other = window.Tabs.SelectedTabId ?? throw new StepFailed("no second tab");
        window.Apply(model => model.SelectTab(tabId));
        RepoLayoutView layout = await ShownLayoutAsync(window, tabId, before);
        XamlRoot root = layout.XamlRoot ?? throw new StepFailed("the tab's layout is not in a window");
        UIElement graph = layout.QaGraph.Canvas;
        graph.Focus(FocusState.Programmatic);
        bool graphFocused = await PollAsync(() => FocusInside(root, graph), FocusLimit);
        lock (_gate)
        {
            _result.SecondTab = other != tabId && window.Tabs.SelectedTabId == tabId;
            _result.GraphFocusedBefore = graphFocused;
        }

        Step("setup");

        Opened opened = await OpenAsync(window, tabId, () =>
        {
            bool shown = RootToggle(window, root) && window.Terminals.StateOf(tabId).Shown;
            lock (_gate)
                _result.ShownByRootKey = shown;
        });
        TerminalWebView view = opened.View;

        _step = "focus";
        // Read before any probe focus: the open's own focus request.
        bool focused = await PollAsync(() => TerminalWebView.HasFocus(root), FocusLimit);
        bool active = await UntilAsync(view, "histqCase.active()", FocusLimit);
        lock (_gate)
        {
            _result.TerminalFocused = focused;
            _result.TextareaActive = active;
            _result.PageHasFocus = view.PageHasFocus;
        }

        Step("focus");

        _step = "terminal-key";
        await EmulateFocusAsync(view);
        int changes = 0;
        int toggles = 0;
        void OnState(Guid id)
        {
            if (id == tabId)
                changes++;
        }

        void OnToggle(string name)
        {
            if (name == "toggle-terminal")
                toggles++;
        }

        window.Terminals.StateChanged += OnState;
        view.ShortcutRequested += OnToggle;
        try
        {
            await CtrlKeyAsync(view, 192, "`", "Backquote");
            await PollAsync(() => !window.Terminals.StateOf(tabId).Shown, FocusLimit);
            await Task.Delay(Settle);
        }
        finally
        {
            window.Terminals.StateChanged -= OnState;
            view.ShortcutRequested -= OnToggle;
        }

        bool back = await PollAsync(() => FocusInside(root, graph), FocusLimit);
        lock (_gate)
        {
            _result.ToggleShortcuts = toggles;
            _result.StateChangesOnKey = changes;
            _result.HiddenByTerminalKey = !window.Terminals.StateOf(tabId).Shown;
            _result.FocusBackToGraph = back;
        }

        Step("terminal-key");

        _step = "editor";
        RepoTabSession repo = window.SessionOf(tabId) ?? throw new StepFailed("the tab's session is gone");
        bool? editorFocused = null;
        if (file is not null)
        {
            repo.OpenEditorFor(file);
            FileEditorView editor = await EditorAsync(layout, repo);
            editorFocused = editor.QaFocusText() && await PollAsync(() => FocusInside(root, editor), FocusLimit);
        }

        bool reopened = RootToggle(window, root) && window.Terminals.StateOf(tabId) is { Shown: true, IsPending: false };
        bool refocused = await PollAsync(() => TerminalWebView.HasFocus(root), FocusLimit);
        lock (_gate)
        {
            _result.EditorFocused = editorFocused;
            _result.EditorToggled = file is null ? null : reopened;
            _result.ReopenedByRootKey = reopened;
            _result.TerminalFocusedAfterReopen = refocused;
            _result.PageHasFocusAfterReopen = view.PageHasFocus;
        }

        Step("editor");

        _step = "ctrl-keys";
        await FocusAsync(view);
        await Task.Delay(Settle);
        Guid[] tabsBefore = [.. window.Tabs.Tabs.Select(tab => tab.Id)];
        Guid? selectedBefore = window.Tabs.SelectedTabId;
        int windowsBefore = window.Manager.Windows.Count;
        var typed = new List<byte>();
        void OnInput(byte[] bytes) => typed.AddRange(bytes);
        view.Input += OnInput;
        try
        {
            await CtrlKeyAsync(view, 'W', "w", "KeyW");
            await Task.Delay(Pace);
            await CtrlKeyAsync(view, 'T', "t", "KeyT");
            await Task.Delay(Pace);
            await CtrlKeyAsync(view, 'N', "n", "KeyN");
            await Task.Delay(Settle);
        }
        finally
        {
            view.Input -= OnInput;
        }

        lock (_gate)
        {
            _result.CtrlWToShell = typed.Contains(0x17);
            _result.CtrlTToShell = typed.Contains(0x14);
            _result.CtrlNToShell = typed.Contains(0x0E);
            _result.TabsUnchanged = window.Tabs.Tabs.Select(tab => tab.Id).SequenceEqual(tabsBefore)
                && window.Tabs.SelectedTabId == selectedBefore;
            _result.WindowsUnchanged = window.Manager.Windows.Count == windowsBefore
                && window.Manager.Windows.Contains(window);
        }

        Step("ctrl-keys");

        _step = "ctrl-tab";
        await CollectCspAsync(view);
        int nextTabs = 0;
        void OnNext(string name)
        {
            if (name == "next-tab")
                nextTabs++;
        }

        view.ShortcutRequested += OnNext;
        try
        {
            await CtrlKeyAsync(view, 9, "Tab", "Tab");
            await Task.Delay(Settle);
        }
        finally
        {
            view.ShortcutRequested -= OnNext;
        }

        lock (_gate)
        {
            _result.NextTabShortcuts = nextTabs;
            _result.TabSwitched = window.Tabs.SelectedTabId == other;
        }

        Step("ctrl-tab");
    }

    /// <summary>new-tab: the launch folder's tab shows the drawer pending with no shell, the restored tabs none; then
    /// the placeholder's start (a click into it) opens a shell.</summary>
    private async Task NewTabAsync(WindowManager windows)
    {
        _step = "opened";
        string folder = _openFolder ?? throw new StepFailed($"new-tab needs {OpenFlag} <repo>");
        bool setting = windows.Preferences.Get<bool>(PrefKey.TerminalOpenWithNewTab);
        MainWindow? window = null;
        Guid? opened = null;
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < StartLimit)
        {
            (window, opened) = windows.Windows
                .SelectMany(w => w.Tabs.Tabs.Where(tab => SamePath(tab.Path, folder)).Select(tab => (w, (Guid?)tab.Id)))
                .FirstOrDefault();
            if (window is not null && opened is { } id && window.Terminals.StateOf(id).Shown)
                break;
            await Task.Delay(Poll);
        }

        // A late show or start of any tab would land meanwhile.
        await Task.Delay(Settle * 2);
        TerminalDrawerState state = window is not null && opened is { } found ? window.Terminals.StateOf(found) : default;
        RepoLayoutView? layout = window is not null && opened is { } shownId
            ? window.QaContentHost.MenuHostOf(shownId) as RepoLayoutView
            : null;
        (MainWindow Window, Guid Id)[] restored =
        [
            .. windows.Windows.SelectMany(w => w.Tabs.Tabs.Where(tab => tab.Path is not null && tab.Id != opened)
                .Select(tab => (w, tab.Id))),
        ];
        lock (_gate)
        {
            _result.SettingOn = setting;
            _result.OpenedTabFound = opened is not null;
            _result.OpenedShown = state.Shown;
            _result.OpenedPending = state.IsPending;
            _result.OpenedNoShell = state.Session is null && state.Error is null;
            _result.PlaceholderMounted = layout?.Terminal is { Session: null, View: null };
            _result.RestoredTabs = restored.Length;
            _result.RestoredShowNone = restored.All(entry =>
                entry.Window.Terminals.StateOf(entry.Id) is { Shown: false, Session: null });
        }

        if (window is null || opened is not { } openedId || !state.Shown)
            throw new StepFailed("the launch folder's tab did not show the drawer");
        Step("opened");

        Opened started = await OpenAsync(window, openedId);
        lock (_gate)
            _result.StartedFromPlaceholder = true;
        await CollectCspAsync(started.View);
    }

    /// <summary>buttons: the command bar's Terminal toggle and View › Show / Hide Terminal through their automation
    /// peers (each raises the control's click), their titles and check, then greyed on a Welcome tab.</summary>
    private async Task ButtonsAsync(MainWindow window, Guid tabId)
    {
        _step = "pending";
        Microsoft.UI.Xaml.Controls.Primitives.ToggleButton button = window.QaCommandBar.QaTerminalButton;
        Shell.TitleBar bar = window.QaTitleBar;
        bool enabled = await PollAsync(() => button.IsEnabled, FocusLimit);
        bool hiddenTitle = IsItem(bar.QaOpenedTerminalItem(), "Show Terminal", true);
        window.Terminals.Show(tabId);
        bool pendingChecked = button.IsChecked == true && window.Terminals.StateOf(tabId).IsPending;
        bool pendingTitle = IsItem(bar.QaOpenedTerminalItem(), "Show Terminal", true);
        window.Terminals.Close(tabId);
        lock (_gate)
        {
            _result.ButtonEnabledOnRepo = enabled;
            _result.MenuShowWhenHidden = hiddenTitle;
            _result.CheckedWhenPending = pendingChecked;
            _result.MenuShowWhenPending = pendingTitle;
        }

        Step("pending");

        int clicks = 0;
        button.Click += (_, _) => clicks++;
        var toggle = new Microsoft.UI.Xaml.Automation.Peers.ToggleButtonAutomationPeer(button);
        await OpenAsync(window, tabId, () =>
        {
            bool wasUnchecked = button.IsChecked == false;
            if (button.IsEnabled)
                toggle.Toggle();
            bool shown = window.Terminals.StateOf(tabId).Shown;
            lock (_gate)
            {
                _result.ButtonShows = wasUnchecked && shown;
                _result.CheckedFollowsShow = shown && button.IsChecked == true;
            }
        });

        _step = "menu";
        MenuFlyoutItem item = bar.QaOpenedTerminalItem();
        int menuClicks = 0;
        item.Click += (_, _) => menuClicks++;
        var invoke = new Microsoft.UI.Xaml.Automation.Peers.MenuFlyoutItemAutomationPeer(item);
        bool hideTitle = IsItem(item, "Hide Terminal", true);
        invoke.Invoke();
        bool menuHid = !window.Terminals.StateOf(tabId).Shown;
        bool uncheckedAfter = button.IsChecked == false;
        bool showTitle = IsItem(bar.QaOpenedTerminalItem(), "Show Terminal", true);
        invoke.Invoke();
        bool menuShowed = window.Terminals.StateOf(tabId) is { Shown: true, IsPending: false };
        bool checkedAfter = button.IsChecked == true;
        lock (_gate)
        {
            _result.MenuHideWhenStarted = hideTitle;
            _result.MenuHides = menuHid;
            _result.UncheckedAfterMenuHide = uncheckedAfter;
            _result.MenuShowAfterHide = showTitle;
            _result.MenuShows = menuShowed;
            _result.CheckedAfterMenuShow = checkedAfter;
        }

        // While the page shows (the drawer keeps it after the hides).
        if (window.QaContentHost.MenuHostOf(tabId) is RepoLayoutView { Terminal.View: { } page })
            await CollectCspAsync(page);
        else
            lock (_gate)
                _cspUnread = true;
        Step("menu");

        _step = "hide";
        if (button.IsEnabled)
            toggle.Toggle();
        lock (_gate)
        {
            _result.ButtonHides = !window.Terminals.StateOf(tabId).Shown && button.IsChecked == false;
            _result.ButtonClicks = clicks;
            _result.MenuClicks = menuClicks;
        }

        Step("hide");

        _step = "welcome";
        window.Apply(model => model.OpenTab(null));
        bool greyed = await PollAsync(() => !button.IsEnabled, FocusLimit);
        bool menuGreyed = !bar.QaOpenedTerminalItem().IsEnabled;
        lock (_gate)
        {
            _result.ButtonDisabledOnWelcome = greyed;
            _result.MenuDisabledOnWelcome = menuGreyed;
        }

        Step("welcome");
    }

    /// <summary>paste: synthetic paste and drop stopped in the page, then a clipboard text with ESC[201~ through the
    /// host's paste: the shell gets it without the ESC.</summary>
    private async Task PasteAsync(MainWindow window, Guid tabId)
    {
        Opened opened = await OpenAsync(window, tabId);
        TerminalWebView view = opened.View;
        if (opened.Dialect != Dialect.Cmd)
            throw new StepFailed($"the paste case runs with {ShellFlag} cmd");

        _step = "prompt";
        // A short prompt: the pasted text's echo never wraps.
        await CommandAsync(view, "prompt $G");
        await Task.Delay(Settle);
        await PromptAsync(view);
        await FocusAsync(view);
        await Task.Delay(Settle);
        Step("prompt");

        var typed = new List<byte>();
        int pastes = 0;
        void OnInput(byte[] bytes) => typed.AddRange(bytes);
        void OnPaste(string name)
        {
            if (name == "paste")
                pastes++;
        }

        view.Input += OnInput;
        view.ShortcutRequested += OnPaste;
        try
        {
            _step = "synthetic";
            ClearClipboard();
            bool cleared = await ReadClipboardAsync() is null;
            bool pasteStopped = (await QueryAsync(view, "histqCase.synthPaste()")).ValueKind == JsonValueKind.True;
            bool dropStopped = (await QueryAsync(view, "histqCase.synthDrop()")).ValueKind == JsonValueKind.True;
            await Task.Delay(Settle);
            lock (_gate)
            {
                _result.ClipboardCleared = cleared;
                _result.SyntheticPastePrevented = pasteStopped;
                _result.SyntheticDropPrevented = dropStopped;
                _result.SyntheticInputBytes = typed.Count;
                _result.SyntheticPasteRequests = pastes;
            }

            Step("synthetic");

            _step = "host-paste";
            typed.Clear();
            pastes = 0;
            var package = new DataPackage();
            package.SetText(PasteText);
            Clipboard.SetContent(package);
            bool set = string.Equals(await ReadClipboardAsync(), PasteText, StringComparison.Ordinal);
            await CtrlKeyAsync(view, 'V', "v", "KeyV");
            bool ringFiltered = await PollAsync(() => opened.Session.QaRingContains(FilteredPasteBytes), OutputLimit);
            await Task.Delay(Settle);
            byte[] input = [.. typed];
            lock (_gate)
            {
                _result.ClipboardSet = set;
                _result.HostPasteRequests = pastes;
                _result.PasteInputFiltered = input.AsSpan().IndexOf(FilteredPasteBytes) >= 0;
                _result.PasteInputInjected = input.AsSpan().IndexOf(PasteBytes) >= 0;
                _result.PasteBracketed = input.AsSpan().StartsWith("\e[200~"u8);
                _result.RingHasFiltered = ringFiltered;
                _result.RingHasEscForm = opened.Session.QaRingContains(PasteBytes);
            }

            Step("host-paste");
        }
        finally
        {
            view.Input -= OnInput;
            view.ShortcutRequested -= OnPaste;
            ClearClipboard();
        }

        await ClearLineAsync(view);
        await CollectCspAsync(view);
    }

    /// <summary>settings: Settings › Terminal's first frame and font list, then the drawer following a font, size,
    /// cursor and bold change without a shell restart.</summary>
    private async Task SettingsAsync(WindowManager windows, MainWindow window, Guid tabId)
    {
        Opened opened = await OpenAsync(window, tabId);
        TerminalWebView view = opened.View;
        TerminalSession session = opened.Session;
        int pid = session.ProcessId;

        _step = "pane";
        Settings.TerminalPane? pane = null;
        long firstFrameAt = 0;
        bool sameFrame = false;
        bool paneAtFirstFrame = false;
        long frameAt = 0;
        bool rowsAtFrame = false;
        bool fontsAtFrame = false;
        void OnCreated(Settings.TerminalPane made) => pane ??= made;
        void OnFrame(object? sender, object e)
        {
            if (firstFrameAt == 0)
            {
                // The open call's frame: Terminal selected, its page or the shell's skeleton showing (the UI rule's
                // placeholder in the same frame; the shell builds a pane on a later turn).
                firstFrameAt = Stopwatch.GetTimestamp();
                sameFrame = windows.QaSettings?.QaShowsPane("terminal") == true;
                paneAtFirstFrame = pane is not null;
            }

            if (pane is null || frameAt != 0)
                return;
            frameAt = Stopwatch.GetTimestamp();
            rowsAtFrame = pane.IsContentShown && pane.QaRowsShown;
            fontsAtFrame = pane.QaFonts is not null;
        }

        Settings.TerminalPane.QaCreated += OnCreated;
        CompositionTarget.Rendering += OnFrame;
        long openAt = Stopwatch.GetTimestamp();
        bool selectedInCall;
        try
        {
            windows.OpenSettings("terminal");
            selectedInCall = windows.QaSettings?.SelectedPane == "terminal";
            if (!await PollAsync(() => frameAt != 0, SettleLimit))
                throw new TimeoutException("the Terminal pane did not show");
        }
        finally
        {
            Settings.TerminalPane.QaCreated -= OnCreated;
            CompositionTarget.Rendering -= OnFrame;
        }

        lock (_gate)
        {
            _result.SelectedInCall = selectedInCall;
            _result.OpenToFirstFrameMs =
                Math.Round(Stopwatch.GetElapsedTime(openAt, firstFrameAt).TotalMilliseconds, 1);
            _result.PaneSameFrame = sameFrame;
            _result.PaneAtFirstFrame = paneAtFirstFrame;
            _result.OpenToPaneFrameMs = Math.Round(Stopwatch.GetElapsedTime(openAt, frameAt).TotalMilliseconds, 1);
            _result.RowsAtPaneFrame = rowsAtFrame;
            _result.FontsAtPaneFrame = fontsAtFrame;
        }

        Step("pane");

        _step = "fonts";
        Settings.TerminalPane shown = pane!;
        if (!await PollAsync(() => shown.QaFonts is not null, OutputLimit))
            throw new TimeoutException("the font list was not filled");
        IReadOnlyList<string> fonts = shown.QaFonts!;
        lock (_gate)
            _result.FontCount = fonts.Count;
        // Closed before the changes, so it never covers the drawer's page (an occluded page skips its frames, and
        // with them the fit). The changes are saved as the pane saves them.
        windows.QaSettings?.Close();
        Step("fonts");

        _step = "font";
        Preferences preferences = windows.Preferences;
        string savedFont = preferences.Get<string>(PrefKey.TerminalFontName);
        string font = fonts.FirstOrDefault(name => !name.Equals("Cascadia Mono", StringComparison.OrdinalIgnoreCase)
                                                   && !name.Equals(savedFont, StringComparison.Ordinal))
                      ?? "Consolas";
        string family = TerminalDrawer.FontFamilyCss(font);
        await windows.SetPreference(PrefKey.TerminalFontName, font);
        bool fontReached = await UntilAsync(view, "histqTerminal.term.options.fontFamily === "
                                                  + JsonSerializer.Serialize(family), OutputLimit);
        lock (_gate)
            _result.FontReached = fontReached;
        // The font's own fit (a frame later) settles before the size's grid is read.
        await Task.Delay(Settle);
        Step("font");

        _step = "size";
        int size = preferences.Get<double>(PrefKey.TerminalFontSize) is 16.0 ? 18 : 16;
        (short columns, short rows) = (view.Columns, view.Rows);
        await windows.SetPreference(PrefKey.TerminalFontSize, (double)size);
        bool sizeReached = await UntilAsync(view, $"histqTerminal.term.options.fontSize === {size}", OutputLimit);
        bool resized = await PollAsync(() => view.Columns != columns || view.Rows != rows, OutputLimit);
        lock (_gate)
        {
            _result.SizeReached = sizeReached;
            _result.GridResizedWithSize = resized;
        }

        Step("size");

        _step = "cursor";
        string cursor = preferences.Get<string>(PrefKey.TerminalCursor) == "bar" ? "underline" : "bar";
        await windows.SetPreference(PrefKey.TerminalCursor, cursor);
        bool cursorReached =
            await UntilAsync(view, $"histqTerminal.term.options.cursorStyle === '{cursor}'", OutputLimit);
        lock (_gate)
            _result.CursorReached = cursorReached;
        Step("cursor");

        _step = "bold";
        bool bold = !preferences.Get<bool>(PrefKey.TerminalBoldText);
        string weight = bold ? "bold" : "normal";
        await windows.SetPreference(PrefKey.TerminalBoldText, bold);
        bool boldReached =
            await UntilAsync(view, $"histqTerminal.term.options.fontWeightBold === '{weight}'", OutputLimit);
        lock (_gate)
            _result.BoldReached = boldReached;
        Step("bold");

        _step = "kept";
        bool kept = (await QueryAsync(view,
            "histqTerminal.term.options.fontFamily === " + JsonSerializer.Serialize(family)
            + $" && histqTerminal.term.options.fontSize === {size}"
            + $" && histqTerminal.term.options.cursorStyle === '{cursor}'"
            + $" && histqTerminal.term.options.fontWeightBold === '{weight}'")).ValueKind == JsonValueKind.True;
        bool alive;
        try
        {
            using Process shell = Process.GetProcessById(pid);
            alive = !shell.HasExited;
        }
        catch (ArgumentException)
        {
            alive = false;
        }

        bool sameSession = window.QaContentHost.MenuHostOf(tabId) is RepoLayoutView { Terminal: { } drawer }
                           && ReferenceEquals(drawer.Session, session) && ReferenceEquals(drawer.View, view);
        lock (_gate)
        {
            _result.OptionsKept = kept;
            _result.SamePid = alive && sameSession && session.ProcessId == pid && !session.IsEnded;
            _result.SameView = sameSession && view.IsReplayDone;
        }

        Step("kept");
        await CollectCspAsync(view);
    }

    // Shared steps.

    /// <summary>The drawer opened as a click opens it (or by <paramref name="open"/>), once its shell started and its
    /// page replayed, at its first prompt; the shell's file name recorded.</summary>
    private async Task<Opened> OpenAsync(MainWindow window, Guid tabId, Action? open = null)
    {
        _step = "open";
        if (open is null)
            window.Terminals.Open(tabId);
        else
            open();
        long start = Stopwatch.GetTimestamp();
        TerminalSession session;
        TerminalWebView view;
        while (true)
        {
            if (window.Terminals.StateOf(tabId).Error is not null)
                throw new StepFailed("the drawer refused to start the shell");
            if (window.QaContentHost.MenuHostOf(tabId) is RepoLayoutView
                {
                    Terminal: { Session: { IsStarted: true } started, View: { IsReplayDone: true } page },
                })
            {
                (session, view) = (started, page);
                break;
            }

            if (Stopwatch.GetElapsedTime(start) > StartLimit)
                throw new TimeoutException("the drawer's shell and page did not start");
            await Task.Delay(Poll);
        }

        _views.Add(view);
        string name;
        using (Process shell = Process.GetProcessById(session.ProcessId))
            name = shell.ProcessName + ".exe";
        lock (_gate)
            _result.Shell = name;
        Dialect dialect = name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase) ? Dialect.Cmd
            : name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
              || name.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
                ? Dialect.PowerShell
                : throw new StepFailed("the shell is neither cmd nor PowerShell");
        await PromptAsync(view);
        Step("open");
        return new Opened(session, view, dialect);
    }

    private async Task PromptAsync(TerminalWebView view)
    {
        if (!await UntilAsync(view, "histqCase.prompt()", StartLimit))
            throw new TimeoutException("no prompt was drawn");
    }

    /// <summary>A line typed, then Enter.</summary>
    private static async Task CommandAsync(TerminalWebView view, string line)
    {
        await TypeAsync(view, line);
        await Task.Delay(Pace);
        await TypeAsync(view, "\r");
    }

    /// <summary>Esc (cmd and PSReadLine clear the line), alone, then the prompt.</summary>
    private async Task ClearLineAsync(TerminalWebView view)
    {
        await TypeAsync(view, "\e");
        await Task.Delay(EscapeWait);
        await PromptAsync(view);
    }

    /// <summary>Text into the page's xterm as typed input (its input message to the host).</summary>
    private static async Task TypeAsync(TerminalWebView view, string text)
    {
        if (!IsOk(await QueryAsync(view, "histqCase.type(" + JsonSerializer.Serialize(text) + ")")))
            throw new StepFailed("the page did not take the typed text");
    }

    private static string PrintCommand(Dialect dialect, string fixture) =>
        dialect == Dialect.Cmd ? $"type \"{fixture}\"" : $"Get-Content -Raw -LiteralPath '{fixture}'";

    private static string Fixture(TerminalSession session, string name) =>
        QaTerminalRun.FixturePath(session.Folder, name)
        ?? throw new StepFailed($"{name} is in neither the repo folder nor its parent");

    /// <summary>The hook (installed when missing), then <paramref name="expression"/>'s value; null while the page has
    /// no terminal.</summary>
    private static Task<JsonElement> QueryAsync(TerminalWebView view, string expression) =>
        QaTerminalRun.EvalAsync(view, "(" + Hook + ") === 'ok' ? (" + expression + ") : null");

    /// <summary>Polls a boolean query; a page reloading or not built yet reads as false.</summary>
    private static async Task<bool> UntilAsync(TerminalWebView view, string expression, TimeSpan limit)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < limit)
        {
            try
            {
                if ((await QueryAsync(view, expression)).ValueKind == JsonValueKind.True)
                    return true;
            }
            catch (InvalidOperationException)
            {
                // The page is loading again or its WebView2 is not started: asked again.
            }

            await Task.Delay(Poll);
        }

        return false;
    }

    /// <summary>The root <c>PreviewKeyDown</c>'s Ctrl+` branch (Accelerators.Attach) as a key press runs it: nothing
    /// while a terminal page has the focus, else ToggleTerminal; false when skipped.</summary>
    private static bool RootToggle(MainWindow window, XamlRoot root)
    {
        if (TerminalWebView.HasFocus(root))
            return false;
        Accelerators.Run(AppCommand.ToggleTerminal, window);
        return true;
    }

    /// <summary>The keyboard focus in <paramref name="root"/> is <paramref name="element"/> or inside it.</summary>
    private static bool FocusInside(XamlRoot root, UIElement element)
    {
        for (var node = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root) as DependencyObject;
             node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, element))
                return true;
        }

        return false;
    }

    /// <summary>Polls <paramref name="condition"/> on the UI thread until it holds; false after
    /// <paramref name="limit"/>.</summary>
    private static async Task<bool> PollAsync(Func<bool> condition, TimeSpan limit)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) > limit)
                return false;
            await Task.Delay(Poll);
        }

        return true;
    }

    /// <summary>Tab <paramref name="tabId"/>'s repo layout once the window shows it: selected, mounted, Visible, loaded
    /// and in the window's live tree (a XamlRoot). The case can start before the window's first frame (the repo tab is
    /// found as soon as its layout is mounted), so the layout may not be loaded yet; fetched anew on every poll, as a
    /// switch can mount a new one. Fails after <see cref="SettleLimit"/> with what was missing (and whether the layout
    /// is still <paramref name="before"/>).</summary>
    private static async Task<RepoLayoutView> ShownLayoutAsync(MainWindow window, Guid tabId, RepoLayoutView? before)
    {
        RepoLayoutView? layout = null;
        bool shown = await PollAsync(() =>
        {
            layout = window.QaContentHost.MenuHostOf(tabId) as RepoLayoutView;
            return window.Tabs.SelectedTabId == tabId
                && layout is { Visibility: Visibility.Visible, IsLoaded: true, XamlRoot: not null };
        }, SettleLimit);
        if (shown && layout is not null)
            return layout;
        throw new StepFailed(
            $"the tab's layout was not shown after {SettleLimit.TotalSeconds} s: selected "
            + $"{window.Tabs.SelectedTabId == tabId}, mounted {layout is not null}, same as before "
            + $"{layout is not null && ReferenceEquals(layout, before)}, visible "
            + $"{layout?.Visibility == Visibility.Visible}, loaded {layout?.IsLoaded == true}, in a window "
            + $"{layout?.XamlRoot is not null}");
    }

    /// <summary>A root-level file of <paramref name="folder"/> the editor can open (not hidden, at most 64 KB; first
    /// by ordinal name); null for none.</summary>
    private static string? EditorFile(string folder) =>
        Directory.EnumerateFiles(folder)
            .Where(path => !Path.GetFileName(path).StartsWith('.') && new FileInfo(path).Length <= EditorFileLimit)
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>The editor's view once its text shows.</summary>
    private static async Task<FileEditorView> EditorAsync(RepoLayoutView layout, RepoTabSession repo)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < OutputLimit)
        {
            if (repo.Editor?.Content is EditorContent.Text && layout.QaDiff?.QaEditor is { } view)
                return view;
            if (repo.Editor?.Content is EditorContent.Refused)
                throw new StepFailed("the file editor refused the repo's first root-level file");
            await Task.Delay(Poll);
        }

        throw new TimeoutException("the file editor's text did not show");
    }

    /// <summary>The same folder (full paths, without a trailing separator, case-insensitive as Windows').</summary>
    private static bool SamePath(string? path, string other) =>
        path is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(other)),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>The menu item shows <paramref name="title"/> and is enabled as <paramref name="enabled"/>.</summary>
    private static bool IsItem(MenuFlyoutItem item, string title, bool enabled) =>
        string.Equals(item.Text, title, StringComparison.Ordinal) && item.IsEnabled == enabled;

    /// <summary>Ctrl+<paramref name="key"/> by DevTools key events (keyDown without text, then keyUp) into the page's
    /// focused element.</summary>
    private static async Task CtrlKeyAsync(TerminalWebView view, int virtualKey, string key, string name)
    {
        foreach (string type in (string[])["rawKeyDown", "keyUp"])
        {
            string parameters = JsonSerializer.Serialize(new
            {
                type,
                modifiers = CtrlModifier,
                windowsVirtualKeyCode = virtualKey,
                nativeVirtualKeyCode = virtualKey,
                key,
                code = name,
            });
            if (await view.QaCallDevToolsProtocolAsync("Input.dispatchKeyEvent", parameters) is null)
                throw new StepFailed("the page's WebView2 is gone");
        }
    }

    /// <summary>The page counts as focused for DevTools input (best effort: an experimental method), its own focus
    /// untouched.</summary>
    private static async Task EmulateFocusAsync(TerminalWebView view)
    {
        try
        {
            await view.QaCallDevToolsProtocolAsync("Emulation.setFocusEmulationEnabled", """{"enabled":true}""");
        }
        catch (Exception)
        {
            // Best effort.
        }
    }

    /// <summary>Empties the clipboard; another process holding it leaves it as it was.</summary>
    private static void ClearClipboard()
    {
        try
        {
            Clipboard.Clear();
        }
        catch (COMException)
        {
            // The probe's text stays.
        }
    }

    private static async Task FocusAsync(TerminalWebView view)
    {
        await EmulateFocusAsync(view);
        await QueryAsync(view, "histqCase.focus()");
    }

    private static async Task MouseAsync(TerminalWebView view, string type, ClickPoint at, int modifiers)
    {
        bool button = type is "mousePressed" or "mouseReleased";
        string parameters = JsonSerializer.Serialize(new
        {
            type,
            x = at.X,
            y = at.Y,
            modifiers,
            button = button ? "left" : "none",
            buttons = type == "mousePressed" ? 1 : 0,
            clickCount = button ? 1 : 0,
        });
        if (await view.QaCallDevToolsProtocolAsync("Input.dispatchMouseEvent", parameters) is null)
            throw new StepFailed("the page's WebView2 is gone");
    }

    /// <summary>Adds the page's CSP violation count; a page that cannot be read leaves the total unread (a FAIL).</summary>
    private async Task CollectCspAsync(TerminalWebView view)
    {
        JsonElement count;
        try
        {
            count = await QaTerminalRun.EvalAsync(
                view, "globalThis.histqTerminal ? globalThis.histqTerminal.counters.csp : null");
        }
        catch (InvalidOperationException)
        {
            count = default;
        }

        lock (_gate)
        {
            if (count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out int n))
                _result.CspViolations = (_result.CspViolations ?? 0) + n;
            else
                _cspUnread = true;
        }
    }

    /// <summary>The view's back-pressure calls counted (no production change: the session set these on attach).</summary>
    private void WatchPauses(TerminalWebView view)
    {
        Action? pause = view.PauseReading;
        Action? resume = view.ResumeReading;
        view.PauseReading = () =>
        {
            Interlocked.Increment(ref _pauses);
            _paused = true;
            pause?.Invoke();
        };
        view.ResumeReading = () =>
        {
            _paused = false;
            resume?.Invoke();
        };
    }

    private static void OnSentinel(string json, TaskCompletionSource<(long At, double Gap, int Frames)> sentinel)
    {
        long now = Stopwatch.GetTimestamp();
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement m = document.RootElement;
        if (!m.TryGetProperty("kind", out JsonElement kind) || kind.ValueKind != JsonValueKind.String
            || kind.GetString() != "sentinel")
        {
            return;
        }

        double gap = m.TryGetProperty("gap", out JsonElement g) && g.TryGetDouble(out double value) ? value : 0;
        int frames = m.TryGetProperty("frames", out JsonElement f) && f.TryGetInt32(out int count) ? count : 0;
        sentinel.TrySetResult((now, gap, frames));
    }

    private void OnHostFrame(object? sender, object e)
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastHostFrame != 0)
            _maxHostGap = Math.Max(_maxHostGap, now - _lastHostFrame);
        _lastHostFrame = now;
        _hostFrames++;
    }

    /// <summary>The front window's selected repo tab once its layout and session are mounted.</summary>
    private static async Task<(MainWindow Window, Guid TabId)> RepoTabAsync(WindowManager windows)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TabLimit)
        {
            if (windows.Windows.FirstOrDefault() is { } window && window.QaContentHost.QaShownLayout(window.Tabs) is not null
                && window.Tabs.SelectedTabId is { } id && window.SessionOf(id) is not null)
            {
                return (window, id);
            }

            await Task.Delay(Poll);
        }

        throw new TimeoutException("no repo tab was shown (open one with -HistqOpen <repo>)");
    }

    /// <summary>The positive control: the app's own environment holds the runner's seeded variables (read only as
    /// booleans).</summary>
    private static (bool Seen, int Parts) Control()
    {
        static string? Read(string name) => Environment.GetEnvironmentVariable(name);
        bool[] parts =
        [
            !string.IsNullOrEmpty(Read(s_shellVariables[1])),
            !string.IsNullOrEmpty(Read(s_shellVariables[2])),
            !string.IsNullOrEmpty(Read(s_shellVariables[3])),
            string.Equals(Read("GIT_CONFIG_COUNT"), "1", StringComparison.Ordinal),
            string.Equals(Read("GIT_CONFIG_KEY_0"), ConfigKey, StringComparison.Ordinal),
            string.Equals(Read("GIT_CONFIG_VALUE_0"), "1", StringComparison.Ordinal),
        ];
        int held = parts.Count(part => part);
        return (held == parts.Length, held);
    }

    /// <summary>A <c>PING</c> process started after <paramref name="shell"/> whose parent is it; null after 10 s.</summary>
    private static async Task<Process?> GrandchildAsync(Process shell)
    {
        DateTime shellStart = shell.StartTime;
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < RingLimit)
        {
            foreach (Process process in Process.GetProcessesByName("PING"))
            {
                bool child;
                try
                {
                    child = ParentOf(process) == shell.Id && process.StartTime >= shellStart;
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                {
                    child = false;
                }

                if (child)
                    return process;
                process.Dispose();
            }

            await Task.Delay(Poll);
        }

        return null;
    }

    /// <summary>The parent process id (PROCESS_BASIC_INFORMATION.InheritedFromUniqueProcessId); null when unreadable.</summary>
    private static int? ParentOf(Process process)
    {
        var information = new nint[6];
        return NtQueryInformationProcess(process.Handle, 0, information, information.Length * nint.Size, out _) == 0
            ? (int)information[5]
            : null;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        nint process, int informationClass, [Out] nint[] information, int length, out int returned);

    /// <summary>Waits off the UI thread: ms from <paramref name="from"/> until the handle is signalled, null after
    /// <see cref="GoneLimit"/>.</summary>
    private static Task<double?> GoneAsync(Process process, long from) => Task.Run(() =>
        process.WaitForExit(GoneLimit) ? QaTerminalRun.Ms(from, Stopwatch.GetTimestamp()) : (double?)null);

    private Process Track(Process process)
    {
        _processes.Add(process);
        return process;
    }

    private static async Task<string?> ReadClipboardAsync()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                DataPackageView content = Clipboard.GetContent();
                return content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : null;
            }
            catch (Exception error) when (error is COMException or UnauthorizedAccessException)
            {
                // Another process holds the clipboard: read again.
                await Task.Delay(Poll);
            }
        }

        return null;
    }

    private static async Task WaitAsync(Task task, TimeSpan limit, string what)
    {
        try
        {
            await task.WaitAsync(limit);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(what);
        }
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, TimeSpan limit, string what)
    {
        try
        {
            return await task.WaitAsync(limit);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(what);
        }
    }

    private static bool IsOk(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() == "ok";

    private static int IntOf(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : -1;

    /// <summary>The case's checks on what was recorded (qa-data.sh check-terminal grades the same); null when every one
    /// holds.</summary>
    private string? Check()
    {
        lock (_gate)
        {
            CaseProbe r = _result;
            (bool Ok, string What)[] common =
            [
                (r.FailedStep is null, $"{r.FailedStep}: the step failed"),
                (!r.Crash, "the app crashed"),
                (r.ControlSeen == true, "the positive control did not hold"),
                (r.NonOriginRequests == 0, "a request outside the page's origin"),
                (r.DroppedMessages == 0, "a page message was dropped"),
                (r.CspViolations == 0, "a CSP violation, or a page not read"),
            ];
            (bool Ok, string What)[] own = _case switch
            {
                "env" =>
                [
                    (r.ProfileBound == true, "no profile was bound to the tab"),
                    (r.ProfileIsSeeded == true, "the tab's profile is not the seeded one"),
                    (r.NameMatchesProfile == true, "git config user.name did not print the profile's name"),
                    (r.ShellSeesPath == true, "the shell's check did not see PATH"),
                    (r.AbsentMark == true, "the seeded mark reached the shell"),
                    (r.AbsentGitHelper == true, "the git prompt helper reached the shell"),
                    (r.AbsentSshHelper == true, "the ssh prompt helper reached the shell"),
                    (r.AbsentConfigPair == true, "the inherited config pair reached the shell"),
                ],
                "tab-close" or "window-close" =>
                [
                    (_case == "tab-close" ? r.SecondTab == true : r.SecondWindow == true, "no second tab or window"),
                    (r.ShellAliveBeforeClose == true, "the shell was not alive before the close"),
                    (r.GrandchildAliveBeforeClose == true, "the grandchild was not alive before the close"),
                    (r.Closed == true, "the close did not run"),
                    (r.ShellGoneMs is <= 2000, "the shell was not gone within 2 s"),
                    (r.GrandchildGoneMs is <= 2000, "the grandchild was not gone within 2 s"),
                ],
                "remount" =>
                [
                    (r.MarkerShownLive == true, "the marker was not drawn"),
                    (r.Evicted == true, "the layout was not unmounted"),
                    (r.ShellSurvivedUnmount == true, "the shell did not survive the unmount"),
                    (r.SubscribedBeforeReady == true, "the new page was ready before the probe watched it"),
                    (r.MarkerReplayed == true, "the replay did not show the marker"),
                    (r.InputBeforeReplayDone == 0, "input reached the shell before replay-done"),
                    (r.ReplayInputDropped is >= 1, "no answer of the replayed page was dropped"),
                    (r.AnsweredAfterRemount == true, "the shell did not answer after the remount"),
                ],
                "cat5mb-hidden" =>
                [
                    (r.SecondTab == true, "no second tab"),
                    (r.SwitchedBeforeEnd == true, "the print ended before the switch"),
                    (r.HiddenUntilSentinel == true, "the tab was shown before the sentinel"),
                    (r.RingSentinelMs is <= 10000, "the sentinel did not reach the ring within 10 s"),
                    (r.PausesWhileHidden == 0, "the reader was paused while hidden"),
                    (r.PausedAfterHide == false, "the reader stayed paused after the hide"),
                    (r.SentinelDrawnAfterShow == true, "the sentinel was not drawn after the show"),
                ],
                "osc52" =>
                [
                    (r.ClipboardSet == true, "the known clipboard text was not set"),
                    (r.Osc52Hits is >= 1, "the OSC 52 sequence did not reach the page"),
                    (r.ClipboardUnchanged == true, "the clipboard changed"),
                ],
                "osc8" =>
                [
                    (r.LinksFound == 3, "not every link was on screen"),
                    (r.LinksRecorded == 1, "not exactly one link was taken"),
                    (r.WebLinkRecorded == true, "the taken link is not the https one"),
                    (r.BrowserLaunched == 0, "the record-only browser launch was bypassed"),
                ],
                "keys" =>
                [
                    (r.SecondTab == true, "no second tab"),
                    (r.GraphFocusedBefore == true, "the graph did not have the focus first"),
                    (r.ShownByRootKey == true, "Ctrl+`'s root route did not show the drawer"),
                    (r.TerminalFocused == true, "the opened terminal did not take the focus"),
                    (r.TextareaActive == true, "xterm's textarea is not the page's focus"),
                    (r.ToggleShortcuts == 1, "not exactly one toggle-terminal shortcut"),
                    (r.StateChangesOnKey == 1, "the terminal's Ctrl+` did not toggle exactly once"),
                    (r.HiddenByTerminalKey == true, "the terminal's Ctrl+` did not hide the drawer"),
                    (r.FocusBackToGraph == true, "the focus did not go back to the graph"),
                    (r.EditorChecked == false || r.EditorFocused == true, "the file editor did not take the focus"),
                    (r.EditorChecked == false || r.EditorToggled == true, "Ctrl+` from the file editor did not toggle"),
                    (r.ReopenedByRootKey == true, "Ctrl+`'s root route did not show the drawer again"),
                    (r.TerminalFocusedAfterReopen == true, "the reopened terminal did not take the focus"),
                    (r.CtrlWToShell == true, "Ctrl+W did not reach the shell"),
                    (r.CtrlTToShell == true, "Ctrl+T did not reach the shell"),
                    (r.CtrlNToShell == true, "Ctrl+N did not reach the shell"),
                    (r.TabsUnchanged == true, "a tab opened, closed or was selected"),
                    (r.WindowsUnchanged == true, "a window opened or closed"),
                    (r.NextTabShortcuts == 1, "not exactly one next-tab shortcut"),
                    (r.TabSwitched == true, "Ctrl+Tab did not switch to the other tab"),
                ],
                "new-tab" =>
                [
                    (r.SettingOn == true, "Open terminal with each new tab is off (seed it)"),
                    (r.OpenedTabFound == true, "the launch folder's tab was not found"),
                    (r.OpenedShown == true, "the opened tab did not show the drawer"),
                    (r.OpenedPending == true, "the opened tab's drawer is not pending"),
                    (r.OpenedNoShell == true, "the opened tab started a shell"),
                    (r.PlaceholderMounted == true, "the opened tab's drawer has no placeholder"),
                    (r.RestoredTabs is >= 1, "no restored tab (seed session.json)"),
                    (r.RestoredShowNone == true, "a restored tab showed the drawer"),
                    (r.StartedFromPlaceholder == true, "the placeholder's start did not open a shell"),
                ],
                "buttons" =>
                [
                    (r.ButtonEnabledOnRepo == true, "Terminal is greyed on a repo tab"),
                    (r.MenuShowWhenHidden == true, "View › Show Terminal is not offered for a hidden drawer"),
                    (r.CheckedWhenPending == true, "Terminal is not checked for a pending drawer"),
                    (r.MenuShowWhenPending == true, "View › Show Terminal is not offered for a pending drawer"),
                    (r.ButtonShows == true, "Terminal's click did not show the drawer"),
                    (r.CheckedFollowsShow == true, "Terminal is not checked once shown"),
                    (r.MenuHideWhenStarted == true, "View › Hide Terminal is not offered for a started drawer"),
                    (r.MenuHides == true, "View › Hide Terminal did not hide the drawer"),
                    (r.UncheckedAfterMenuHide == true, "Terminal stayed checked after the menu hid the drawer"),
                    (r.MenuShowAfterHide == true, "View › Show Terminal is not offered after the hide"),
                    (r.MenuShows == true, "View › Show Terminal did not show the drawer"),
                    (r.CheckedAfterMenuShow == true, "Terminal is not checked after the menu showed the drawer"),
                    (r.ButtonHides == true, "Terminal's click did not hide the drawer"),
                    (r.ButtonClicks == 2, "not exactly two Terminal clicks"),
                    (r.MenuClicks == 2, "not exactly two View menu clicks"),
                    (r.ButtonDisabledOnWelcome == true, "Terminal is not greyed on a Welcome tab"),
                    (r.MenuDisabledOnWelcome == true, "View › Show Terminal is not greyed on a Welcome tab"),
                ],
                "paste" =>
                [
                    (r.ClipboardCleared == true, "the clipboard was not emptied"),
                    (r.SyntheticPastePrevented == true, "the synthetic paste was not stopped"),
                    (r.SyntheticDropPrevented == true, "the synthetic drop was not stopped"),
                    (r.SyntheticInputBytes == 0, "the synthetic paste or drop reached the shell"),
                    (r.SyntheticPasteRequests == 1, "not exactly one paste request for the synthetic paste"),
                    (r.ClipboardSet == true, "the known clipboard text was not set"),
                    (r.HostPasteRequests == 1, "not exactly one paste request for Ctrl+V"),
                    (r.PasteInputFiltered == true, "the pasted text did not reach the shell without its ESC"),
                    (r.PasteInputInjected == false, "the pasted ESC[201~ reached the shell"),
                    (r.RingHasFiltered == true, "the shell did not echo the filtered text"),
                    (r.RingHasEscForm == false, "the shell's output holds the ESC form"),
                ],
                "settings" =>
                [
                    (r.PaneSameFrame == true, "Settings did not show Terminal (page or skeleton) in the open's frame"),
                    (r.OpenToPaneFrameMs is >= 0, "the Terminal pane's first frame was not timed"),
                    (r.RowsAtPaneFrame == true, "the Terminal pane's rows did not show in its first frame"),
                    (r.FontCount is >= 1, "no installed monospaced font was listed"),
                    (r.FontReached == true, "the font did not reach the page"),
                    (r.SizeReached == true, "the font size did not reach the page"),
                    (r.GridResizedWithSize == true, "the new font size did not resize the grid"),
                    (r.CursorReached == true, "the cursor did not reach the page"),
                    (r.BoldReached == true, "bold text did not reach the page"),
                    (r.OptionsKept == true, "a later change reset an earlier option"),
                    (r.SamePid == true, "the shell was restarted"),
                    (r.SameView == true, "the page was replaced"),
                ],
                _ =>
                [
                    (r.CatDoneMs is <= 5000, "the 5 MB print over 5 s"),
                    (r.MaxHostFrameGapMs is <= 100, "a host frame gap over 100 ms"),
                    (r.MaxPageFrameGapMs is <= 100, "a page frame gap over 100 ms"),
                ],
            };
            return common.Concat(own).FirstOrDefault(row => !row.Ok).What;
        }
    }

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

    /// <summary>Writes terminal-&lt;case&gt;.json; a failed write is only traced. Any thread.</summary>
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
            Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
        }
    }

    /// <summary>The drawer's shell, its page and the shell's command dialect.</summary>
    private sealed record Opened(TerminalSession Session, TerminalWebView View, Dialect Dialect);

    /// <summary>A point in the page's CSS pixels (the hook's <c>point</c>).</summary>
    private sealed record ClickPoint(double X, double Y);

    /// <summary>A failure of the run's own (its message is a fixed text, written to the probe).</summary>
    private sealed class StepFailed(string message) : Exception(message);

    /// <summary>Probes\terminal-&lt;case&gt;.json: measures stay null until measured.</summary>
    private sealed class CaseProbe
    {
        public bool StateDirMode { get; set; }
        public bool Refused { get; set; }
        public string? Refusal { get; set; }
        public bool? Ok { get; set; }
        public string? Error { get; set; }
        public int? Exit { get; set; }
        public string? EndedBy { get; set; }
        public string? FailedStep { get; set; }
        public string? Case { get; set; }
        public string? ShellChoice { get; set; }
        public string? Shell { get; set; }
        public bool? ControlSeen { get; set; }
        public int? ControlParts { get; set; }
        public int? Views { get; set; }
        public int? NonOriginRequests { get; set; }
        public int? DroppedMessages { get; set; }

        /// <summary>INFO: <see cref="DroppedMessages"/> by reason (<see cref="TerminalWebView.QaDroppedReasons"/>,
        /// summed over the views); empty when none was dropped.</summary>
        public SortedDictionary<string, int> DroppedReasons { get; set; } = new(StringComparer.Ordinal);

        public int? CspViolations { get; set; }
        public bool Crash { get; set; }

        // env
        public bool? ProfileBound { get; set; }
        public bool? ProfileIsSeeded { get; set; }
        public bool? NameMatchesProfile { get; set; }
        public bool? ShellSeesPath { get; set; }
        public bool? AbsentMark { get; set; }
        public bool? AbsentGitHelper { get; set; }
        public bool? AbsentSshHelper { get; set; }
        public bool? AbsentConfigPair { get; set; }

        // tab-close, window-close (and cat5mb-hidden's second tab)
        public bool? SecondTab { get; set; }
        public bool? SecondWindow { get; set; }
        public bool? ShellAliveBeforeClose { get; set; }
        public bool? GrandchildAliveBeforeClose { get; set; }
        public bool? Closed { get; set; }
        public double? ShellGoneMs { get; set; }
        public double? GrandchildGoneMs { get; set; }

        // remount
        public bool? MarkerShownLive { get; set; }
        public bool? DsrInRing { get; set; }
        public bool? Evicted { get; set; }
        public bool? ShellSurvivedUnmount { get; set; }
        public bool? SubscribedBeforeReady { get; set; }
        public int? InputBeforeReplayDone { get; set; }
        public int? ReplayInputDropped { get; set; }
        public bool? MarkerReplayed { get; set; }
        public bool? AnsweredAfterRemount { get; set; }

        // cat5mb-hidden
        public bool? SwitchedBeforeEnd { get; set; }
        public bool? PausedAfterHide { get; set; }
        public double? RingSentinelMs { get; set; }
        public bool? HiddenUntilSentinel { get; set; }
        public int? PausesWhileHidden { get; set; }
        public bool? SentinelDrawnAfterShow { get; set; }

        // osc52
        public bool? ClipboardSet { get; set; }
        public int? Osc52Hits { get; set; }
        public bool? Osc52InRing { get; set; }
        public bool? ClipboardUnchanged { get; set; }

        // osc8
        public int? LinksFound { get; set; }
        public int? LinksRecorded { get; set; }
        public bool? WebLinkRecorded { get; set; }
        public int? BrowserLaunched { get; set; }

        // cat5mb
        public double? CatDoneMs { get; set; }
        public int? HostFrames { get; set; }
        public double? MaxHostFrameGapMs { get; set; }
        public int? PageFrames { get; set; }
        public double? MaxPageFrameGapMs { get; set; }
        public string? Renderer { get; set; }
        public int? Columns { get; set; }
        public int? Rows { get; set; }

        // keys
        public bool? GraphFocusedBefore { get; set; }
        public bool? ShownByRootKey { get; set; }
        public bool? TerminalFocused { get; set; }
        public bool? TextareaActive { get; set; }

        /// <summary>INFO: the page's focus-state (false in a background run without focus emulation).</summary>
        public bool? PageHasFocus { get; set; }

        public bool? PageHasFocusAfterReopen { get; set; }
        public int? ToggleShortcuts { get; set; }
        public int? StateChangesOnKey { get; set; }
        public bool? HiddenByTerminalKey { get; set; }
        public bool? FocusBackToGraph { get; set; }
        public bool? EditorChecked { get; set; }
        public bool? EditorFocused { get; set; }
        public bool? EditorToggled { get; set; }
        public bool? ReopenedByRootKey { get; set; }
        public bool? TerminalFocusedAfterReopen { get; set; }
        public bool? CtrlWToShell { get; set; }
        public bool? CtrlTToShell { get; set; }
        public bool? CtrlNToShell { get; set; }
        public bool? TabsUnchanged { get; set; }
        public bool? WindowsUnchanged { get; set; }
        public int? NextTabShortcuts { get; set; }
        public bool? TabSwitched { get; set; }

        // new-tab
        public bool? SettingOn { get; set; }
        public bool? OpenedTabFound { get; set; }
        public bool? OpenedShown { get; set; }
        public bool? OpenedPending { get; set; }
        public bool? OpenedNoShell { get; set; }
        public bool? PlaceholderMounted { get; set; }
        public int? RestoredTabs { get; set; }
        public bool? RestoredShowNone { get; set; }
        public bool? StartedFromPlaceholder { get; set; }

        // buttons
        public bool? ButtonEnabledOnRepo { get; set; }
        public bool? MenuShowWhenHidden { get; set; }
        public bool? CheckedWhenPending { get; set; }
        public bool? MenuShowWhenPending { get; set; }
        public bool? ButtonShows { get; set; }
        public bool? CheckedFollowsShow { get; set; }
        public bool? MenuHideWhenStarted { get; set; }
        public bool? MenuHides { get; set; }
        public bool? UncheckedAfterMenuHide { get; set; }
        public bool? MenuShowAfterHide { get; set; }
        public bool? MenuShows { get; set; }
        public bool? CheckedAfterMenuShow { get; set; }
        public bool? ButtonHides { get; set; }
        public int? ButtonClicks { get; set; }
        public int? MenuClicks { get; set; }
        public bool? ButtonDisabledOnWelcome { get; set; }
        public bool? MenuDisabledOnWelcome { get; set; }

        // paste (and osc52's clipboardSet)
        public bool? ClipboardCleared { get; set; }
        public bool? SyntheticPastePrevented { get; set; }
        public bool? SyntheticDropPrevented { get; set; }
        public int? SyntheticInputBytes { get; set; }
        public int? SyntheticPasteRequests { get; set; }
        public int? HostPasteRequests { get; set; }
        public bool? PasteInputFiltered { get; set; }
        public bool? PasteInputInjected { get; set; }
        public bool? PasteBracketed { get; set; }
        public bool? RingHasFiltered { get; set; }
        public bool? RingHasEscForm { get; set; }

        // settings
        public bool? SelectedInCall { get; set; }
        public double? OpenToFirstFrameMs { get; set; }
        public bool? PaneSameFrame { get; set; }
        public bool? PaneAtFirstFrame { get; set; }
        public double? OpenToPaneFrameMs { get; set; }
        public bool? RowsAtPaneFrame { get; set; }
        public bool? FontsAtPaneFrame { get; set; }
        public int? FontCount { get; set; }
        public bool? FontReached { get; set; }
        public bool? SizeReached { get; set; }
        public bool? GridResizedWithSize { get; set; }
        public bool? CursorReached { get; set; }
        public bool? BoldReached { get; set; }
        public bool? OptionsKept { get; set; }
        public bool? SamePid { get; set; }
        public bool? SameView { get; set; }

        public List<string> Steps { get; set; } = [];
    }
}
#endif
