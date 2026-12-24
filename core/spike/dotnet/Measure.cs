// What every experiment needs: the clock, the peak memory, the git of the app, and the hashes that compare both sides.
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Histq.Core;

namespace CoreSpike;

internal sealed class HarnessException(string message) : Exception(message);

internal enum Side
{
    Rust,
    Native,
}

/// <summary>Counts, times, flags and hashes, as the JSON line shows them.</summary>
internal sealed class Metrics : Dictionary<string, object>
{
    public Metrics()
        : base(StringComparer.Ordinal)
    {
    }

    public Metrics Add(Metrics others)
    {
        foreach (var (name, value) in others)
            this[name] = value;
        return this;
    }

    public int Int(string name) => (int)this[name];

    public string Text(string name) => (string)this[name];

    public bool Flag(string name) => (bool)this[name];
}

// Clock and memory

internal static partial class Measure
{
    public static double MsSince(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    /// <summary>The smallest value that 95% of <paramref name="values"/> do not exceed, the median and the largest, in
    /// ms.</summary>
    public static (double P95, double Median, double Max) Spread(List<long> values)
    {
        if (values.Count == 0)
            throw new HarnessException("nothing was measured");
        var sorted = values.Order().ToArray();
        double Ms(int at) => sorted[at] * 1000.0 / Stopwatch.Frequency;
        return (Ms((sorted.Length * 95 + 99) / 100 - 1), Ms(sorted.Length / 2), Ms(sorted.Length - 1));
    }

    /// <summary>The most memory this process ever used, in MiB: the footprint on the Mac, the working set on Windows.</summary>
    public static double PeakMb()
    {
        if (OperatingSystem.IsMacOS())
            return MacProcess.PeakFootprint() / 1_048_576.0;
        using var self = Process.GetCurrentProcess();
        return self.PeakWorkingSet64 / 1_048_576.0;
    }

    /// <summary>Where a slow run went: this process's processor time, how long .NET stopped it to collect garbage, and
    /// its peak. Not judged.</summary>
    public static Metrics Costs() => new()
    {
        ["own_cpu_ms"] = Environment.CpuUsage.TotalTime.TotalMilliseconds,
        ["gc_pause_ms"] = GC.GetTotalPauseDuration().TotalMilliseconds,
        ["peak_mb"] = PeakMb(),
    };

    /// <summary>Polls <paramref name="condition"/> for up to <paramref name="seconds"/>, without blocking a thread.
    /// Whether it became true.</summary>
    public static async Task<bool> WaitAsync(double seconds, Func<bool> condition)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (MsSince(start) > seconds * 1000)
                return false;
            await Task.Delay(1).ConfigureAwait(false);
        }

        return true;
    }
}

// Git

/// <summary>The git the app would use, with the environment of its reads.</summary>
internal sealed class Git
{
    private Git(string executable, string cwd, IReadOnlyDictionary<string, string> environment, GitRunner runner)
    {
        Executable = executable;
        Cwd = cwd;
        Environment = environment;
        Runner = runner;
    }

    public string Executable { get; }

    public string Cwd { get; }

    public IReadOnlyDictionary<string, string> Environment { get; }

    public GitRunner Runner { get; }

    public static async Task<Git> OpenAsync(string repo)
    {
        var executable = (await GitExecutable.ResolveAsync().ConfigureAwait(false)).ExecutablePath;
        var runner = new GitRunner(executable);
        var cwd = Path.GetFullPath(repo);
        var environment = await GitInvocation.ReadEnvironmentAsync(
            null, GitInvocation.BaseEnvironment(gitExecutable: executable), runner, cwd).ConfigureAwait(false);
        return new Git(executable, cwd, environment, runner);
    }

    /// <summary>Reads the repository's packs once, so that git finds them in the file cache. Otherwise the first of
    /// several runs pays for the disk, and run-gate.sh always starts with the rust side.</summary>
    public void WarmUp()
    {
        var buffer = new byte[1 << 18];
        foreach (var folder in new[] { "pack", "info" })
        {
            foreach (var path in Directory.EnumerateFiles(Path.Combine(Cwd, ".git", "objects", folder)))
            {
                using var file = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
                while (file.Read(buffer) > 0)
                {
                }
            }
        }
    }

    public GitCommand Command(params IReadOnlyList<string> args) => new(Executable, args, Cwd, Environment);
}

// Proofs

/// <summary>SHA-256 over fields that cannot run into each other: a text has its length in front. The same bytes as the
/// Swift harness, so the hashes of the same input are the same there.</summary>
internal sealed class Proof
{
    private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly ArrayBufferWriter<byte> _buffer = new();

    public void Add(long number)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(_buffer.GetSpan(8), number);
        _buffer.Advance(8);
        if (_buffer.WrittenCount > 1 << 16)
            Flush();
    }

    public void Add(string text)
    {
        Add(Encoding.UTF8.GetByteCount(text));
        Encoding.UTF8.GetBytes(text, _buffer);
    }

    /// <summary>What the protocol lists for <c>rows_hash</c>.</summary>
    public void Add(Commit commit, GraphRow row)
    {
        Add(commit.Hash);
        Add(commit.Parents);
        Add(commit.AuthorName);
        Add(commit.AuthorEmail);
        Add(commit.AuthorDate.ToUnixTimeSeconds());
        Add(commit.CommitterDate.ToUnixTimeSeconds());
        Add(commit.Subject);
        Add(row.Lane);
        Add(row.Width);
        Add(row.Color);
        foreach (var half in new[] { row.Top, row.Bottom })
        {
            Add(half.Length);
            foreach (var segment in half)
            {
                Add(segment.Shape switch
                {
                    GraphSegmentShape.Straight => 0,
                    GraphSegmentShape.BendIn => 1,
                    _ => 2,
                });
                Add(segment.From);
                Add(segment.To);
                Add(segment.Color);
                Add(segment.IsDashed ? 1 : 0);
                Add(segment.Owner);
            }
        }
    }

    /// <summary>Every field.</summary>
    public void Add(Commit commit)
    {
        Add(commit.Hash);
        Add(commit.AuthorName);
        Add(commit.AuthorEmail);
        Add(commit.CommitterName);
        Add(commit.CommitterEmail);
        Add(commit.Subject);
        Add(commit.Body);
        Add(commit.Parents);
        Add(commit.AuthorDate.ToUnixTimeSeconds());
        Add(commit.CommitterDate.ToUnixTimeSeconds());
    }

    /// <summary>Call it once, at the end.</summary>
    public string Hex()
    {
        Flush();
        return Convert.ToHexStringLower(_sha.GetHashAndReset());
    }

    private void Add(IReadOnlyList<string> parents)
    {
        Add(parents.Count);
        foreach (var parent in parents)
            Add(parent);
    }

    private void Flush()
    {
        _sha.AppendData(_buffer.WrittenSpan);
        _buffer.ResetWrittenCount();
    }
}

// The Mac

/// <summary>A process as the kernel knows it: <c>libproc</c>, whose structures are plain bytes here.</summary>
internal static unsafe partial class MacProcess
{
    private const int BsdInfoSize = 136;
    private const int UsageSize = 296;
    private const uint Zombie = 5;

    public readonly record struct Info(uint Status, uint Parent, ulong StartSeconds, ulong StartMicroseconds)
    {
        public bool IsZombie => Status == Zombie;

        public bool IsSameProcess(Info other) =>
            StartSeconds == other.StartSeconds && StartMicroseconds == other.StartMicroseconds;
    }

    /// <summary>Null when there is no such process. A zombie still counts as one.</summary>
    public static Info? Find(int pid)
    {
        var info = stackalloc byte[BsdInfoSize];
        // PROC_PIDTBSDINFO, a struct proc_bsdinfo; 1: look among the zombies too.
        if (proc_pidinfo(pid, 3, 1, info, BsdInfoSize) != BsdInfoSize)
            return null;
        return new Info(*(uint*)(info + 4), *(uint*)(info + 16), *(ulong*)(info + 120), *(ulong*)(info + 128));
    }

    /// <summary><c>ri_lifetime_max_phys_footprint</c> of <c>rusage_info_v4</c>, in bytes.</summary>
    public static ulong PeakFootprint()
    {
        var usage = stackalloc byte[UsageSize];
        if (proc_pid_rusage(Environment.ProcessId, 4, usage) != 0)
            throw new HarnessException(string.Create(
                CultureInfo.InvariantCulture, $"proc_pid_rusage failed: {Marshal.GetLastPInvokeError()}"));
        return *(ulong*)(usage + 240);
    }

    public static void Kill(int pid) => _ = kill(pid, 9);

    [LibraryImport("libproc")]
    private static partial int proc_pidinfo(int pid, int flavor, ulong argument, void* buffer, int size);

    [LibraryImport("libproc", SetLastError = true)]
    private static partial int proc_pid_rusage(int pid, int flavor, void* buffer);

    [LibraryImport("libc")]
    private static partial int kill(int pid, int signal);
}
