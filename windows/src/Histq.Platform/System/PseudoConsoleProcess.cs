// Mac: SwiftTerm's LocalProcess, with the lifetime of App/Terminal/TerminalPanel.swift 91-143 at ee39bcc (start once,
// end = hang-up then terminate, reaped off the main thread within 2 s).
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Console;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

// Not Histq.Platform.System: that namespace would hide System for every System.-qualified name under Histq.Platform.
namespace Histq.Platform.SystemServices;

/// <summary>
/// One program (the terminal's shell) on a Windows pseudo console (ConPTY): subscribe to <see cref="Output"/> and
/// <see cref="Exited"/>, then call <see cref="Start"/> once, so no byte and no exit is missed.
/// <para>
/// Windows deviations from the Mac: the process tree runs in its own job (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, no
/// breakaway) and ends when the job closes, instead of a SIGHUP, so a GUI program started from the shell ends with it
/// too; and argv[0] is the exe path, never a login shell's <c>-name</c>.
/// </para>
/// <para>
/// Threading: <see cref="Output"/> is raised on a background reader thread, <see cref="Exited"/> on a thread-pool
/// thread; handlers must not throw and must not block for long. <see cref="Exited"/> comes once, after the last output
/// (unless closing the pseudo console stalls past 1 s). No new event starts once <see cref="Dispose"/> has begun (one
/// already being raised may still complete), so an end by <see cref="Dispose"/> never raises <see cref="Exited"/>.
/// After <see cref="Exited"/>, the owner still disposes: the job (and any program the shell started) lives until then.
/// <see cref="Write"/>, <see cref="Resize"/>, <see cref="PauseReading"/> and <see cref="ResumeReading"/> may be called
/// from any thread and never wait for the program; after the end they do nothing.
/// </para>
/// </summary>
public sealed class PseudoConsoleProcess : IDisposable
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(1);
    private const int ReadBufferSize = 16 * 1024;

    /// <summary>The most input bytes queued or being written at once; beyond it <see cref="Write"/> refuses.</summary>
    public const int MaxQueuedInputBytes = 4 * 1024 * 1024;

    private readonly Lock _lifetime = new();
    private readonly ManualResetEventSlim _readGate = new(initialState: true);
    private readonly BlockingCollection<byte[]> _writes = [];
    private long _queuedBytes;
    private ClosePseudoConsoleSafeHandle? _console;
    private SafeFileHandle? _job;
    private ProcessWaitHandle? _process;
    private RegisteredWaitHandle? _exitWait;
    private Thread? _reader;
    private Task? _closeConsole;
    private bool _started;
    private volatile bool _disposed;
    private volatile bool _ending;

    /// <summary>Output bytes as ConPTY wrote them (UTF-8 with VT sequences); each chunk is a new array the handler may keep.</summary>
    public event Action<ReadOnlyMemory<byte>>? Output;

    /// <summary>The program's exit code, once it has exited (from a wait on the process, not from the pipe).</summary>
    public event Action<int>? Exited;

    /// <summary>The program's process id (0 before <see cref="Start"/>), for probes.</summary>
    public int ProcessId { get; private set; }

    /// <summary>
    /// Starts <paramref name="exePath"/> (an existing, fully qualified <c>.exe</c>; never a search, a relative name or a
    /// script) in <paramref name="workingFolder"/> (fully qualified, existing) with exactly <paramref name="environment"/>
    /// and a <paramref name="columns"/> x <paramref name="rows"/> console. Throws <see cref="ArgumentException"/>,
    /// <see cref="FileNotFoundException"/> or <see cref="DirectoryNotFoundException"/> for a refused input,
    /// <see cref="Win32Exception"/> or <see cref="COMException"/> when Windows refuses, and
    /// <see cref="InvalidOperationException"/> on a second call.
    /// </summary>
    public void Start(
        string exePath, IReadOnlyList<string> args, string workingFolder,
        IReadOnlyDictionary<string, string> environment, short columns, short rows)
    {
        ArgumentNullException.ThrowIfNull(exePath);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(workingFolder);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        if (exePath.Contains('\0', StringComparison.Ordinal) || exePath.Contains('"', StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(exePath)
            || !Path.GetExtension(exePath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The program is not a fully qualified path to an .exe file.", nameof(exePath));
        if (!File.Exists(exePath)) throw new FileNotFoundException("The program does not exist.", exePath);
        if (workingFolder.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(workingFolder))
            throw new ArgumentException("The working folder is not a fully qualified path.", nameof(workingFolder));
        if (!Directory.Exists(workingFolder)) throw new DirectoryNotFoundException("The working folder does not exist.");
        var commandLine = CommandLine(exePath, args);
        var block = EnvironmentBlock(environment);

        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new InvalidOperationException("The process was already started.");
            _started = true;
            Launch(exePath, commandLine, workingFolder, block, columns, rows);
        }
    }

    /// <summary>
    /// Queues <paramref name="data"/> for the program's input; a writer thread sends it, so a shell that does not read
    /// never blocks the caller. At most <see cref="MaxQueuedInputBytes"/> are held (queued or being written): beyond it
    /// the new input is refused (false) and the older input stays; the queue drains when the program reads again.
    /// True also when there is nothing to send or the program has ended (nothing is refused for a bound).
    /// </summary>
    public bool Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || _ending || _process is null) return true;
        if (Interlocked.Add(ref _queuedBytes, data.Length) > MaxQueuedInputBytes)
        {
            Interlocked.Add(ref _queuedBytes, -data.Length);
            return false;
        }
        try
        {
            _writes.Add(data.ToArray());
        }
        catch (InvalidOperationException)
        {
            // The end completed the queue.
            Interlocked.Add(ref _queuedBytes, -data.Length);
        }
        return true;
    }

    /// <summary>Resizes the console. Throws <see cref="COMException"/> when Windows refuses.</summary>
    public void Resize(short columns, short rows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        var console = _console;
        if (console is null || _ending) return;
        try
        {
            PInvoke.ResizePseudoConsole(console, new COORD { X = columns, Y = rows }).ThrowOnFailure();
        }
        catch (ObjectDisposedException)
        {
            // Closed by the end.
        }
    }

    /// <summary>Stops reading output (back-pressure); the program blocks once the pipe is full. No effect after the end.</summary>
    public void PauseReading()
    {
        _readGate.Reset();
        if (_ending) _readGate.Set();
    }

    /// <summary>Reads output again after <see cref="PauseReading"/>.</summary>
    public void ResumeReading() => _readGate.Set();

    /// <summary>
    /// Ends the program and its tree without blocking the caller: on a worker thread, closes the pseudo console (the
    /// reader keeps draining) for at most 1 s, then closes the job (which kills the tree either way), waits at most 1 s
    /// more for the process, and closes the handles. The reader and writer threads close their pipe ends when they stop.
    /// </summary>
    public void Dispose()
    {
        lock (_lifetime)
        {
            if (_disposed) return;
            _disposed = true;
        }
        if (_process is null) return;
        BeginEnd();
        _ = Task.Run(Shutdown);
    }

    private unsafe void Launch(string exePath, char[] commandLine, string workingFolder, char[] block, short columns, short rows)
    {
        SafeFileHandle? inputRead = null, inputWrite = null, outputRead = null, outputWrite = null, job = null;
        ClosePseudoConsoleSafeHandle? console = null;
        void* attributes = null;
        var list = default(LPPROC_THREAD_ATTRIBUTE_LIST);
        HANDLE jobHandle = default; // JOB_LIST points here until DeleteProcThreadAttributeList.
        bool consoleRef = false, jobRef = false;
        PROCESS_INFORMATION info;
        ClearIgnoreCtrlC(); // Before anything starts: children inherit it at creation.
        try
        {
            if (!PInvoke.CreatePipe(out inputRead, out inputWrite, null, 0)
                || !PInvoke.CreatePipe(out outputRead, out outputWrite, null, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            PInvoke.CreatePseudoConsole(new COORD { X = columns, Y = rows }, inputRead, outputWrite, 0, out console)
                .ThrowOnFailure();
            // ConPTY keeps its own copies; ours would hold the output pipe open past ClosePseudoConsole (no EOF).
            inputRead.Dispose();
            outputWrite.Dispose();
            job = CreateJob();

            nuint size = 0;
            PInvoke.InitializeProcThreadAttributeList(default, 2, 0, &size); // Fails by design: it reports the size.
            attributes = NativeMemory.Alloc(size);
            if (!PInvoke.InitializeProcThreadAttributeList(new LPPROC_THREAD_ATTRIBUTE_LIST(attributes), 2, 0, &size))
            {
                NativeMemory.Free(attributes);
                attributes = null;
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            list = new LPPROC_THREAD_ATTRIBUTE_LIST(attributes);

            console.DangerousAddRef(ref consoleRef);
            job.DangerousAddRef(ref jobRef);
            jobHandle = new HANDLE(job.DangerousGetHandle());
            // PSEUDOCONSOLE takes the HPCON value itself; JOB_LIST takes a pointer to a HANDLE array.
            if (!PInvoke.UpdateProcThreadAttribute(list, 0, PInvoke.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    (void*)console.DangerousGetHandle(), (nuint)sizeof(HPCON), null, null)
                || !PInvoke.UpdateProcThreadAttribute(list, 0, PInvoke.PROC_THREAD_ATTRIBUTE_JOB_LIST,
                    &jobHandle, (nuint)sizeof(HANDLE), null, null))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var startup = new STARTUPINFOEXW { lpAttributeList = list };
            startup.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);
            // Null std handles: the app's own (possibly redirected) ones never reach the child, only the ConPTY pipes.
            startup.StartupInfo.dwFlags = STARTUPINFOW_FLAGS.STARTF_USESTDHANDLES;
            fixed (char* application = exePath)
            fixed (char* line = commandLine)
            fixed (char* environmentBlock = block)
            fixed (char* folder = workingFolder)
            {
                if (!PInvoke.CreateProcess(application, line, null, null, false,
                        PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT | PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT,
                        environmentBlock, folder, &startup.StartupInfo, &info))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        catch
        {
            inputWrite?.Dispose();
            outputRead?.Dispose();
            job?.Dispose();
            console?.Dispose(); // No client yet, so ClosePseudoConsole does not wait.
            throw;
        }
        finally
        {
            if (consoleRef) console!.DangerousRelease();
            if (jobRef) job!.DangerousRelease();
            if (attributes is not null)
            {
                PInvoke.DeleteProcThreadAttributeList(list);
                NativeMemory.Free(attributes);
            }
            inputRead?.Dispose();
            outputWrite?.Dispose();
        }

        PInvoke.CloseHandle(info.hThread);
        // The program runs from here on: a failure below ends it (the job's close kills the tree) and frees every
        // handle, leaving no field set for Dispose to use.
        ProcessWaitHandle? process = null;
        FileStream? input = null, output = null;
        try
        {
            process = new ProcessWaitHandle(info.hProcess);
            var reader = new Thread(ReadLoop) { IsBackground = true, Name = "Histq terminal reader" };
            var writer = new Thread(WriteLoop) { IsBackground = true, Name = "Histq terminal writer" };
            input = new FileStream(inputWrite!, FileAccess.Write, bufferSize: 0);
            inputWrite = null;
            output = new FileStream(outputRead!, FileAccess.Read, bufferSize: 0);
            outputRead = null;
            _console = console;
            _job = job;
            _process = process;
            ProcessId = (int)info.dwProcessId;
            _reader = reader;
            reader.Start(output);
            writer.Start(input);
            _exitWait = ThreadPool.RegisterWaitForSingleObject(_process, OnProcessExited, null, Timeout.Infinite, executeOnlyOnce: true);
        }
        catch
        {
            _console = null;
            _job = null;
            _process = null;
            _reader = null;
            ProcessId = 0;
            _writes.CompleteAdding(); // A writer thread that started ends.
            job?.Dispose(); // KILL_ON_JOB_CLOSE ends the tree.
            if (process is null)
                PInvoke.CloseHandle(info.hProcess);
            else
                process.Dispose();
            input?.Dispose(); // Owns inputWrite once created (inputWrite is then null).
            output?.Dispose();
            inputWrite?.Dispose();
            outputRead?.Dispose();
            console?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Clears the process's "ignore Ctrl+C" attribute, which a child inherits at creation: Histq gets it from any
    /// launcher that ignores Ctrl+C (a command runner, a service), and the shell would pass it on, so Ctrl+C (0x03)
    /// would reach PSReadLine as a key but never stop a running console program such as <c>ping</c>. Only the attribute
    /// changes (it lives in the process parameters, so no console is needed); no handler is added or removed. Called
    /// before every start, so a later change by anything else in the process is undone too. A failure is ignored: the
    /// shell still starts, only without Ctrl+C as a signal.
    /// </summary>
    private static void ClearIgnoreCtrlC() => _ = PInvoke.SetConsoleCtrlHandler(null, false);

    private static unsafe SafeFileHandle CreateJob()
    {
        var job = PInvoke.CreateJobObject(null, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!PInvoke.SetInformationJobObject(
                (HANDLE)job.DangerousGetHandle(), JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation, &limits,
                (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)))
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error);
        }
        return job;
    }

    private void ReadLoop(object? state)
    {
        var stream = (FileStream)state!;
        var buffer = new byte[ReadBufferSize];
        try
        {
            while (true)
            {
                _readGate.Wait();
                var count = stream.Read(buffer); // 0 once ClosePseudoConsole breaks the pipe.
                if (count == 0) return;
                if (!_disposed) Output?.Invoke(buffer.AsSpan(0, count).ToArray());
            }
        }
        catch (IOException)
        {
        }
        finally
        {
            stream.Dispose();
        }
    }

    private void WriteLoop(object? state)
    {
        var stream = (FileStream)state!;
        try
        {
            foreach (var bytes in _writes.GetConsumingEnumerable())
            {
                stream.Write(bytes);
                Interlocked.Add(ref _queuedBytes, -bytes.Length);
            }
        }
        catch (IOException)
        {
            // The console is gone.
        }
        finally
        {
            stream.Dispose();
        }
    }

    private void OnProcessExited(object? state, bool timedOut)
    {
        int code;
        try
        {
            code = PInvoke.GetExitCodeProcess(_process!.SafeWaitHandle, out var raw) ? unchecked((int)raw) : -1;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        // The output pipe ends only when the console closes: close it so the reader drains the last output first.
        BeginEnd();
        CloseConsole().Wait(Grace);
        _reader!.Join(Grace);
        if (!_disposed) Exited?.Invoke(code);
    }

    private void Shutdown()
    {
        _exitWait!.Unregister(null);
        CloseConsole().Wait(Grace);
        _job!.Dispose(); // KILL_ON_JOB_CLOSE ends the tree, whether or not the console closed.
        _process!.WaitOne(Grace);
        _process.Dispose();
    }

    /// <summary>Marks the end, releases a paused reader (ClosePseudoConsole may wait on it) and stops the writer.</summary>
    private void BeginEnd()
    {
        _ending = true;
        _readGate.Set();
        _writes.CompleteAdding();
    }

    /// <summary>One close for both ends (exit and Dispose), on a worker: ClosePseudoConsole can block.</summary>
    private Task CloseConsole()
    {
        lock (_lifetime)
            return _closeConsole ??= Task.Run(_console!.Dispose);
    }

    /// <summary>argv[0] is the quoted exe path, then each argument quoted by the CommandLineToArgvW rules; NUL-terminated.</summary>
    private static char[] CommandLine(string exePath, IReadOnlyList<string> args)
    {
        var line = new StringBuilder().Append('"').Append(exePath).Append('"');
        foreach (var arg in args)
        {
            if (arg is null || arg.Contains('\0', StringComparison.Ordinal))
                throw new ArgumentException("An argument is null or holds a NUL character.", nameof(args));
            line.Append(' ');
            AppendQuoted(line, arg);
        }
        return line.Append('\0').ToString().ToCharArray();
    }

    /// <summary>Quotes when empty or holding whitespace or a quote; backslashes are doubled only before a quote.</summary>
    private static void AppendQuoted(StringBuilder line, string arg)
    {
        if (arg.Length > 0 && arg.AsSpan().IndexOfAny(" \t\n\v\"") < 0)
        {
            line.Append(arg);
            return;
        }
        line.Append('"');
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            line.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        line.Append('\\', backslashes * 2).Append('"');
    }

    /// <summary>
    /// <c>name=value</c> NUL-terminated entries sorted case-insensitively (Windows' rule: upper-case ordinal), then a
    /// final NUL. Refuses an empty name, a name holding <c>=</c>, a NUL, and a name given twice in another case.
    /// </summary>
    private static char[] EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var names = environment.Keys.ToList();
        names.Sort(StringComparer.OrdinalIgnoreCase);
        var block = new StringBuilder();
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            var value = environment[name];
            if (name.Length == 0 || name.Contains('=', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal)
                || value is null || value.Contains('\0', StringComparison.Ordinal))
                throw new ArgumentException("An environment name or value is not valid.", nameof(environment));
            if (i > 0 && string.Equals(names[i - 1], name, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The environment names a variable twice.", nameof(environment));
            block.Append(name).Append('=').Append(value).Append('\0');
        }
        if (names.Count == 0) block.Append('\0');
        return block.Append('\0').ToString().ToCharArray();
    }

    /// <summary>Owns the process handle, so a thread-pool wait and WaitOne can use it.</summary>
    private sealed class ProcessWaitHandle : WaitHandle
    {
        public unsafe ProcessWaitHandle(HANDLE process) => SafeWaitHandle = new SafeWaitHandle((IntPtr)process.Value, ownsHandle: true);
    }
}
