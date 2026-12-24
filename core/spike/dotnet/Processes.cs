// Watching real processes, and the Job Objects of Windows.
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace CoreSpike;

/// <summary>A process that ran when it was found. Never mistaken for a later one with its pid: Windows keeps the pid for
/// as long as the open handle here, and the Mac's is compared together with its start time.</summary>
internal sealed class RunningProcess : IDisposable
{
    private readonly Process? _windows;
    private readonly MacProcess.Info _mac;

    private RunningProcess(int pid, Process? windows, MacProcess.Info mac)
    {
        Pid = pid;
        _windows = windows;
        _mac = mac;
    }

    public int Pid { get; }

    /// <summary>The Mac's only.</summary>
    public uint Parent => _mac.Parent;

    public string Name => _windows?.ProcessName ?? "";

    public static RunningProcess? Find(int pid)
    {
        if (!OperatingSystem.IsWindows())
            return MacProcess.Find(pid) is { IsZombie: false } info ? new RunningProcess(pid, null, info) : null;
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null;
        }

        try
        {
            // Opens the handle.
            if (!process.SafeHandle.IsInvalid && !process.HasExited)
                return new RunningProcess(pid, process, default);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            // Gone, or not ours.
        }

        process.Dispose();
        return null;
    }

    /// <summary><paramref name="asZombie"/>: also when it has ended and only waits for its parent. Ours must not: the
    /// core has to fetch its exit. Windows has no zombies.</summary>
    public bool IsThere(bool asZombie = false)
    {
        if (_windows is not null)
            return !_windows.HasExited;
        return MacProcess.Find(Pid) is { } info && info.IsSameProcess(_mac) && (asZombie || !info.IsZombie);
    }

    /// <summary>The Mac's only: on Windows a job ends what is left.</summary>
    public void Kill()
    {
        if (IsThere())
            MacProcess.Kill(Pid);
    }

    public void Dispose() => _windows?.Dispose();
}

/// <summary>
/// A Job Object. <see cref="App"/> has the limits of the app's own (ChildProcessJob.cs of Histq.Platform, which needs a
/// Windows-only target framework). <see cref="Witness"/> lets no process leave, so that it lists every descendant of what
/// was put into it, also those that left the app's job and those whose parent is gone.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class Job : IDisposable
{
    private const uint BreakawayOk = 0x800;
    private const uint KillOnJobClose = 0x2000;
    private const int BasicProcessIdList = 3;
    private const int ExtendedLimitInformation = 9;

    private readonly SafeFileHandle _handle;

    private Job(uint limits)
    {
        _handle = CreateJobObjectW(0, 0);
        if (_handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var information = new ExtendedLimits { LimitFlags = limits };
        if (SetInformationJobObject(_handle, ExtendedLimitInformation, &information, (uint)sizeof(ExtendedLimits)) != 0)
            return;
        var error = Marshal.GetLastPInvokeError();
        _handle.Dispose();
        throw new Win32Exception(error);
    }

    public static Job App() => new(KillOnJobClose | BreakawayOk);

    public static Job Witness() => new(KillOnJobClose);

    /// <summary>Closing it kills its processes.</summary>
    public void Dispose() => _handle.Dispose();

    /// <summary>As <c>ChildProcessJob.Assign</c>: false when the process had already exited, which is no error.</summary>
    public bool Assign(Process process)
    {
        if (AssignProcessToJobObject(_handle, process.SafeHandle) != 0)
            return true;
        // Read before HasExited, whose own calls overwrite it.
        var error = Marshal.GetLastPInvokeError();
        return process.HasExited ? false : throw new Win32Exception(error);
    }

    /// <summary>What the host does with a pid the core reports. False when the process had already exited.</summary>
    public bool Adopt(int pid)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return false;
        }

        using (process)
        {
            try
            {
                return Assign(process);
            }
            catch (InvalidOperationException)
            {
                // It exited before its handle was open.
                return false;
            }
        }
    }

    /// <summary>The processes in the job and in the jobs below it.</summary>
    public int[] Pids()
    {
        const int Most = 4096;
        // Two counts of 32 bits, then the ids, each as large as a pointer.
        var list = new nuint[8 / sizeof(nuint) + Most];
        fixed (nuint* start = list)
        {
            if (QueryInformationJobObject(_handle, BasicProcessIdList, start, (uint)(list.Length * sizeof(nuint)), null) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var count = ((uint*)start)[1];
            var ids = new ReadOnlySpan<nuint>((byte*)start + 8, (int)count);
            var pids = new int[ids.Length];
            for (var at = 0; at < pids.Length; at++)
                pids[at] = (int)ids[at];
            return pids;
        }
    }

    /// <summary>Whether this process itself was started in a job, as some remote shells do. Its children then start in
    /// that job too, which can keep them out of a job that holds other processes.</summary>
    public static bool IsInOne()
    {
        // -1: this process. 0: any job.
        if (IsProcessInJob(-1, 0, out var isInJob) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return isInJob != 0;
    }

    /// <summary>Lets a process run that was started suspended.</summary>
    public static void Resume(Process process)
    {
        var status = NtResumeProcess(process.SafeHandle);
        if (status < 0)
            throw new HarnessException($"NtResumeProcess gave 0x{status:X8}");
    }

    /// <summary><c>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</c> on 64 bits, of which only the flags are set: 144 bytes, with
    /// <c>LimitFlags</c> behind the two 64-bit times of the basic part.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct ExtendedLimits
    {
        [FieldOffset(16)]
        public uint LimitFlags;
    }

    // A BOOL is an int here. The handles are of 64 bits: a SafeHandle or nint.

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial SafeFileHandle CreateJobObjectW(nint security, nint name);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int SetInformationJobObject(SafeFileHandle job, int kind, void* information, uint size);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int QueryInformationJobObject(
        SafeFileHandle job, int kind, void* information, uint size, uint* needed);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int IsProcessInJob(nint process, nint job, out int result);

    [LibraryImport("ntdll")]
    private static partial int NtResumeProcess(SafeProcessHandle process);
}
