// Ported from App/Terminal/TerminalPanel.swift at ee39bcc (RepoTerminal 91-143: started once, ended once, the shell
// reaped off the main thread) and App/Repo/RepoSession.swift at ee39bcc (1378-1383: one terminal per tab, kept while
// its drawer is closed or another tab shows). Windows: the shell's output is kept in a raw ring here, since a drawer's
// page (TerminalWebView) is made again after the layout's keep-alive unmount and replays it.
using System.Runtime.InteropServices;
using Histq.Core;
using Histq.Platform.SystemServices;

namespace Histq.App.Terminal;

/// <summary>
/// One tab's shell: a <see cref="PseudoConsoleProcess"/> in <see cref="Folder"/>, its raw output kept in a 1 MB ring
/// (oldest bytes dropped) under a total byte offset that only grows, and at most one attached
/// <see cref="TerminalWebView"/>. The ring fills whether or not a view is attached or shown, and the reader is never
/// paused for a view that is not live, so a hidden tab's shell never blocks.
/// <para>
/// Output reaches the attached view only after <see cref="Replay"/> or <see cref="CatchUp"/> brought its page in step
/// with the ring, and only while the view takes it: a page that missed bytes (hidden, unloaded) waits for the next
/// <see cref="CatchUp"/>. While attached and live, the page's back-pressure pauses and resumes the reader, its input
/// goes to the shell and its grid size to the console.
/// </para>
/// <para>
/// Threading: <see cref="Start"/> runs off the UI thread; <see cref="Attach"/>, <see cref="Detach"/>,
/// <see cref="IsShown"/>, <see cref="Replay"/> and <see cref="CatchUp"/> on the UI thread; <see cref="End"/> on any.
/// <see cref="Exited"/> is raised on a background thread.
/// </para>
/// </summary>
internal sealed class TerminalSession
{
    /// <summary>The ring's size: what a new page can replay.</summary>
    public const int RingSize = 1024 * 1024;

    /// <summary>The console's size while no view has reported its grid.</summary>
    public const short DefaultColumns = 120;

    public const short DefaultRows = 30;

    private readonly PseudoConsoleProcess _process = new();

    /// <summary>Guards the ring, the offsets, the view and the forwarding state; output is appended under it on the
    /// reader thread, and the UI thread replays under it, so no byte is lost or sent twice.</summary>
    private readonly Lock _gate = new();

    private readonly Action<byte[]> _onInput;
    private readonly Action<short, short> _onResized;

    private byte[]? _ring;
    private long _total;
    private TerminalWebView? _view;

    /// <summary>Output goes to <see cref="_view"/> as it comes: its page has every byte up to <see cref="_total"/>.</summary>
    private bool _forwarding;

    /// <summary>The offset of the first byte the attached view's current page got (<see cref="Replay"/>); null before
    /// it.</summary>
    private long? _pageStart;

    private bool _shown;
    private short _columns = DefaultColumns;
    private short _rows = DefaultRows;
    private volatile bool _started;
    private int _ended;

    /// <param name="folder">The tab's folder (its worktree root), where the shell starts.</param>
    public TerminalSession(string folder)
    {
        Folder = folder;
        _onInput = bytes =>
        {
            if (!_process.Write(bytes))
                InputRefused?.Invoke();
        };
        _onResized = OnResized;
        _process.Output += OnOutput;
        _process.Exited += OnExited;
    }

    /// <summary>The folder the shell starts in.</summary>
    public string Folder { get; }

    /// <summary>The shell's process id (0 before <see cref="Start"/>), for probes.</summary>
    public int ProcessId => _process.ProcessId;

    /// <summary>The shell was started. Any thread.</summary>
    public bool IsStarted => _started;

    /// <summary><see cref="End"/> was called or the shell exited.</summary>
    public bool IsEnded => Volatile.Read(ref _ended) != 0;

    /// <summary>Every output byte so far (the ring holds the last <see cref="RingSize"/> of them). Any thread.</summary>
    public long TotalBytes
    {
        get
        {
            lock (_gate)
                return _total;
        }
    }

    /// <summary>The shell is not reading and its input queue is full: the typed or pasted input was refused (the older
    /// input stays queued). Raised on the thread that sent the input (the UI thread).</summary>
    public event Action? InputRefused;

    /// <summary>The shell exited by itself (exit code); not raised after <see cref="End"/>. Background thread.</summary>
    public event Action<int>? Exited;

    /// <summary>
    /// Whether the attached view may show output: its tab is selected and its drawer shown. Hiding stops the output to
    /// the view (it posts nothing and resumes a paused reader); showing again catches its page up
    /// (<see cref="CatchUp"/>), and when the ring no longer holds what the page lacks, raises
    /// <see cref="ReplayNeeded"/>. UI thread.
    /// </summary>
    public bool IsShown
    {
        get => _shown;
        set
        {
            if (value == _shown)
                return;
            _shown = value;
            lock (_gate)
            {
                if (!value)
                    _forwarding = false;
                if (_view is { } view)
                    view.IsShown = value;
            }

            if (value && !CatchUp())
                ReplayNeeded?.Invoke();
        }
    }

    /// <summary>The attached view's page lacks bytes the ring no longer holds: the drawer loads a fresh page and
    /// <see cref="Replay"/>s it. UI thread.</summary>
    public event Action? ReplayNeeded;

    private static readonly HashSet<string> s_repoVariables =
        new(["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Starts <paramref name="exePath"/> with <paramref name="arguments"/> and <paramref name="environment"/> (without
    /// <c>GIT_DIR</c>, <c>GIT_WORK_TREE</c> and <c>GIT_INDEX_FILE</c>, which would point the shell's git elsewhere than
    /// its folder, whatever the caller passed) in
    /// <see cref="Folder"/>, at the attached view's grid (else <see cref="DefaultColumns"/> x <see cref="DefaultRows"/>).
    /// Once. False, starting nothing, when the session ended first. Throws as
    /// <see cref="PseudoConsoleProcess.Start"/> does for a refused program, folder or environment. Off the UI thread.
    /// </summary>
    public bool Start(string exePath, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment)
    {
        if (IsEnded)
            return false;
        short columns, rows;
        lock (_gate)
            (columns, rows) = (_columns, _rows);
        try
        {
            var inherited = environment
                .Where(pair => !s_repoVariables.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            _process.Start(exePath, arguments, Folder, inherited, columns, rows);
        }
        catch (ObjectDisposedException)
        {
            // Ended while starting.
            return false;
        }

        _started = true;
        // The page may have reported another grid while the console was made.
        short startedColumns = columns, startedRows = rows;
        lock (_gate)
            (columns, rows) = (_columns, _rows);
        if (columns != startedColumns || rows != startedRows)
            Resize(columns, rows);
        return true;
    }

    /// <summary>
    /// Attaches <paramref name="view"/> (detaching the one before): its input goes to the shell, its grid to the
    /// console, its back-pressure to the reader, and it is shown as <see cref="IsShown"/> says. Its pages load to
    /// replay (<see cref="TerminalWebView.LoadAsync"/> with <c>replay: true</c>, also with nothing to replay) and get
    /// output only after <see cref="Replay"/>, which also ends the replay. UI thread.
    /// </summary>
    public void Attach(TerminalWebView view)
    {
        if (ReferenceEquals(view, _view))
            return;
        if (_view is { } old)
            Detach(old);
        lock (_gate)
        {
            _view = view;
            _forwarding = false;
            _pageStart = null;
            view.PauseReading = _process.PauseReading;
            view.ResumeReading = _process.ResumeReading;
            view.IsShown = _shown;
            if (view.Columns > 0 && view.Rows > 0)
                (_columns, _rows) = (view.Columns, view.Rows);
        }

        view.Input += _onInput;
        view.Resized += _onResized;
    }

    /// <summary>Detaches <paramref name="view"/> when it is the attached one: nothing more reaches it, and a reader
    /// it paused reads again. The shell keeps running and the ring keeps filling. UI thread.</summary>
    public void Detach(TerminalWebView view)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(view, _view))
                return;
            _view = null;
            _forwarding = false;
            _pageStart = null;
            view.PauseReading = null;
            view.ResumeReading = null;
        }

        view.Input -= _onInput;
        view.Resized -= _onResized;
        _process.ResumeReading();
    }

    /// <summary>
    /// The attached view's fresh page (ready, loaded to replay): queues the ring from its first line start (from its
    /// start when nothing was dropped yet; nothing for a shell not started), ends the replay
    /// (<see cref="TerminalWebView.EndReplay"/>), then sends the output as it comes. When the view is not live now, the
    /// page gets the bytes and the replay's end at the next <see cref="CatchUp"/>. UI thread.
    /// </summary>
    public void Replay()
    {
        lock (_gate)
        {
            if (_view is not { } view)
                return;
            long start = Math.Max(0, _total - RingSize);
            byte[] bytes = CopyLocked(start);
            int cut = 0;
            if (start > 0)
            {
                // A sequence or line cut at the ring's head would misdraw: from the first line start on.
                int newline = Array.IndexOf(bytes, (byte)'\n');
                cut = newline < 0 ? 0 : newline + 1;
            }

            _pageStart = start + cut;
            _forwarding = view.AppendOutput(bytes.AsSpan(cut));
            if (_forwarding)
                view.EndReplay();
        }
    }

    /// <summary>
    /// Brings the attached, live view's page up to date: the bytes since what it was posted (from the lead byte of a
    /// character the hide left unfinished, since the view's decoder started again), the replay's end when a hide cut it,
    /// then the output as it comes. False when the ring no longer holds them or the page was never replayed: the caller
    /// loads a fresh page and <see cref="Replay"/>s it. True, doing nothing, when no view is attached or it is not live.
    /// UI thread.
    /// </summary>
    public bool CatchUp()
    {
        lock (_gate)
        {
            if (_view is not { IsLive: true } view || _forwarding)
                return true;
            if (_pageStart is not { } pageStart)
                return false;
            long from = pageStart + view.PostedBytes;
            long held = Math.Max(0, _total - RingSize);
            if (from < held || from > _total)
                return false;
            // A character cut by the hide lost its first bytes with the page's decoder: from its lead byte again, also
            // when nothing came after it yet (TerminalUtf8.UnfinishedLength over the last 3 bytes posted).
            long back = Math.Min(3, from - held);
            Span<byte> before = stackalloc byte[3];
            for (int index = 0; index < back; index++)
                before[index] = ByteAtLocked(from - back + index);
            long start = from - TerminalUtf8.UnfinishedLength(before[..(int)back]);
            _forwarding = view.AppendOutput(CopyLocked(start));
            if (_forwarding)
            {
                _pageStart -= from - start; // Posted twice, so pageStart + PostedBytes stays the page's offset.
                if (!view.IsReplayDone)
                    view.EndReplay();
            }

            return true;
        }
    }

    /// <summary>The console made one column narrower, then back (the drawer's replay: a full-screen program draws
    /// again). UI thread.</summary>
    public void NudgeSize()
    {
        short columns, rows;
        lock (_gate)
            (columns, rows) = (_columns, _rows);
        if (columns > 1)
            Resize((short)(columns - 1), rows);
        Resize(columns, rows);
    }

    /// <summary>Ends the shell and its tree (the process's own bounded end, on a worker); <see cref="Exited"/> is not
    /// raised. Once; any thread, never blocks.</summary>
    public void End()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
            return;
        // Dispose waits for a Start holding the process's lock across CreateProcess: not on the caller's thread.
        _ = Task.Run(_process.Dispose);
    }

    /// <summary>Reader thread: into the ring, then to the view while it is in step.</summary>
    private void OnOutput(ReadOnlyMemory<byte> chunk)
    {
        ReadOnlySpan<byte> bytes = chunk.Span;
        lock (_gate)
        {
            AppendLocked(bytes);
            if (_forwarding && _view is { } view && !view.AppendOutput(bytes))
                _forwarding = false;
        }
    }

    /// <summary>The shell exited: the session ends (the process is disposed, which ends what it started).</summary>
    private void OnExited(int code)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
            return;
        _process.Dispose();
        Exited?.Invoke(code);
    }

    private void OnResized(short columns, short rows)
    {
        lock (_gate)
            (_columns, _rows) = (columns, rows);
        Resize(columns, rows);
    }

    private void Resize(short columns, short rows)
    {
        try
        {
            _process.Resize(columns, rows);
        }
        catch (COMException)
        {
            // Windows refused the size: the next resize tries again.
        }
    }

    private void AppendLocked(ReadOnlySpan<byte> bytes)
    {
        long total = _total + bytes.Length;
        if (bytes.Length > RingSize)
            bytes = bytes[^RingSize..];
        byte[] ring = _ring ??= new byte[RingSize];
        int at = (int)((total - bytes.Length) % RingSize);
        int first = Math.Min(bytes.Length, RingSize - at);
        bytes[..first].CopyTo(ring.AsSpan(at));
        bytes[first..].CopyTo(ring);
        _total = total;
    }

#if HISTQ_QA
    /// <summary>QA: whether the ring (the last <see cref="RingSize"/> output bytes) holds <paramref name="needle"/>
    /// (<see cref="QaTerminalCaseRun"/>). Any thread.</summary>
    internal bool QaRingContains(ReadOnlySpan<byte> needle)
    {
        lock (_gate)
            return CopyLocked(Math.Max(0, _total - RingSize)).AsSpan().IndexOf(needle) >= 0;
    }
#endif

    private byte ByteAtLocked(long offset) => _ring![(int)(offset % RingSize)];

    /// <summary>The ring's bytes from offset <paramref name="from"/> (held) to the end.</summary>
    private byte[] CopyLocked(long from)
    {
        var copy = new byte[_total - from];
        if (copy.Length == 0 || _ring is not { } ring)
            return copy;
        int at = (int)(from % RingSize);
        int first = Math.Min(copy.Length, RingSize - at);
        ring.AsSpan(at, first).CopyTo(copy);
        ring.AsSpan(0, copy.Length - first).CopyTo(copy.AsSpan(first));
        return copy;
    }
}
