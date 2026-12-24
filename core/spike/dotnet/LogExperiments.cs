// S4 and S10: reading the history.
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Histq.Core;

namespace CoreSpike;

// The log store

/// <summary>An immutable version of the log in the core.</summary>
internal sealed record LogVersion(CoreHandle Handle, int Total, bool IsComplete);

// The layout of hc_log_rows, from histq_core.h.

[StructLayout(LayoutKind.Sequential)]
internal struct HcRange
{
    public uint Start;
    public uint Count;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HcLogWindow
{
    public ulong Total;
    public uint Count;
    public uint SegmentCount;
    public uint Lanes;
    public uint Complete;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HcLogRow
{
    public long AuthorTime;
    public long CommitterTime;
    public fixed byte Hash[32];
    public HcRange Parents;
    public HcRange AuthorName;
    public HcRange AuthorEmail;
    public HcRange Subject;
    public HcRange Top;
    public HcRange Bottom;
    public uint Lane;
    public uint Width;
    public uint Color;
    public uint HashLength;
}

[StructLayout(LayoutKind.Sequential)]
internal struct HcLogSegment
{
    public uint From;
    public uint To;
    public int Owner;
    public byte Color;
    public byte Shape;
    public byte Dashed;
    public byte Reserved;
}

/// <summary>Rows as the host's own values. The core sends no committer name and no body for a row.</summary>
internal readonly record struct RowWindow(Commit[] Commits, GraphRow[] Rows);

/// <summary>Reads windows into one buffer, as a view does from draw to draw.</summary>
internal sealed unsafe class WindowReader
{
    // ulongs, because the core wants the buffer aligned for them.
    private ulong[] _buffer = new ulong[4096];

    public RowWindow Read(LogVersion version, int first, int count)
    {
        while (true)
        {
            nuint needed = 0;
            fixed (ulong* buffer = _buffer)
            {
                var size = _buffer.Length * sizeof(ulong);
                var status = Native.hc_log_rows(version.Handle, (ulong)first, (uint)count, buffer, (nuint)size, &needed);
                if (status == Native.Ok)
                    return Decode(new ReadOnlySpan<byte>(buffer, size));
                if (status != Native.BufferTooSmall || needed <= (nuint)size)
                    throw new HarnessException($"hc_log_rows gave {status}");
            }

            _buffer = new ulong[(checked((int)needed) + sizeof(ulong) - 1) / sizeof(ulong)];
        }
    }

    private static RowWindow Decode(ReadOnlySpan<byte> buffer)
    {
        var count = (int)MemoryMarshal.Read<HcLogWindow>(buffer).Count;
        var rows = MemoryMarshal.Cast<byte, HcLogRow>(buffer.Slice(sizeof(HcLogWindow), count * sizeof(HcLogRow)));
        var window = new RowWindow(new Commit[count], new GraphRow[count]);
        for (var at = 0; at < count; at++)
        {
            ref readonly var row = ref rows[at];
            var hashLength = (int)row.HashLength;
            string hash;
            fixed (byte* bytes = row.Hash)
                hash = Convert.ToHexStringLower(new ReadOnlySpan<byte>(bytes, hashLength));
            var parents = row.Parents.Count == 0 ? [] : new string[row.Parents.Count];
            for (var parent = 0; parent < parents.Length; parent++)
                parents[parent] = Convert.ToHexStringLower(buffer.Slice((int)row.Parents.Start + parent * hashLength, hashLength));
            window.Commits[at] = new Commit(
                hash, parents, Text(buffer, row.AuthorName), Text(buffer, row.AuthorEmail),
                DateTimeOffset.FromUnixTimeSeconds(row.AuthorTime), DateTimeOffset.FromUnixTimeSeconds(row.CommitterTime),
                Text(buffer, row.Subject), "");
            window.Rows[at] = new GraphRow(
                GraphNode.Commit(hash, parents.Length > 1), (int)row.Lane, (int)row.Color, Segments(buffer, row.Top),
                Segments(buffer, row.Bottom), (int)row.Width);
        }

        return window;
    }

    private static string Text(ReadOnlySpan<byte> buffer, HcRange range) =>
        Encoding.UTF8.GetString(buffer.Slice((int)range.Start, (int)range.Count));

    private static ImmutableArray<GraphSegment> Segments(ReadOnlySpan<byte> buffer, HcRange range)
    {
        var raw = MemoryMarshal.Cast<byte, HcLogSegment>(
            buffer.Slice((int)range.Start, (int)range.Count * sizeof(HcLogSegment)));
        var segments = new GraphSegment[raw.Length];
        for (var at = 0; at < raw.Length; at++)
        {
            ref readonly var segment = ref raw[at];
            var shape = segment.Shape switch
            {
                0 => GraphSegmentShape.Straight,
                1 => GraphSegmentShape.BendIn,
                2 => GraphSegmentShape.BendOut,
                _ => throw new HarnessException("unknown segment shape"),
            };
            segments[at] = new GraphSegment(
                shape, (int)segment.From, (int)segment.To, segment.Color, segment.Dashed != 0, segment.Owner);
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(segments);
    }
}

internal static class LogExperiments
{
    /// <summary><paramref name="onVersion"/> hears of a version at once, on the core's thread.</summary>
    public static IAsyncEnumerable<LogVersion> StoreLog(Git git, Action<LogVersion>? onVersion = null) =>
        Core.StreamAsync<LogVersion>(new CoreRequest { LogRead = new LogRead(git.Command()) }.Message(), (item, writer) =>
        {
            var found = item.Decode(CoreJson.Default.VersionItem).Version;
            var version = new LogVersion(new CoreHandle(found.Handle), found.Total, found.Complete);
            onVersion?.Invoke(version);
            writer.TryWrite(version);
        });

    // S4

    public static async Task<Metrics> S4Async(string mode, string repo, int count, int size)
    {
        var git = await Git.OpenAsync(repo).ConfigureAwait(false);
        var isFinishedMode = mode == "finished";
        // Set on the core's thread, because this one is busy reading then.
        var hasCompleted = false;
        using var handles = new Handles();
        LogVersion? first = null;
        LogVersion? complete = null;
        string[] proofs = [];
        var metrics = new Metrics();
        var versions = StoreLog(git, version =>
        {
            if (version.IsComplete)
                Volatile.Write(ref hasCompleted, true);
        });
        await foreach (var version in versions.ConfigureAwait(false))
        {
            // Given back at the end, not when the garbage collector finds them.
            handles.Add(version.Handle);
            if (version.IsComplete)
            {
                complete = version;
            }
            else if (!isFinishedMode)
            {
                first = version;
                proofs = RowProofs(version, version.Total);
                metrics = ReadWindows(version, count, size, () => Volatile.Read(ref hasCompleted));
            }
        }

        if (complete is null)
            throw new HarnessException("no complete log");
        if (isFinishedMode)
            return ReadWindows(complete, count, size, () => false);
        if (first is null || proofs.Length == 0)
            throw new HarnessException("the log came without a first page");
        var again = new[] { first, complete }.Select(version => RowProofs(version, proofs.Length)).ToArray();
        if (again.Any(rows => rows.Length != proofs.Length))
            throw new HarnessException("the first page lost rows");
        metrics["first_page_changes"] = Enumerable.Range(0, proofs.Length).Count(at => again.Any(rows => rows[at] != proofs[at]));
        metrics["first_page_rows"] = proofs.Length;
        return metrics;
    }

    private sealed class Handles : List<CoreHandle>, IDisposable
    {
        public void Dispose() => ForEach(handle => handle.Dispose());
    }

    /// <summary><paramref name="count"/> reads of <paramref name="size"/> rows. <paramref name="isOver"/> is asked
    /// behind each read, which then does not count, nor does any later one.</summary>
    private static Metrics ReadWindows(LogVersion version, int count, int size, Func<bool> isOver)
    {
        var offsets = Offsets(count, Math.Max(0, version.Total - size));
        var times = new List<long>(count);
        var smallest = int.MaxValue;
        var reader = new WindowReader();
        foreach (var offset in offsets)
        {
            var start = Stopwatch.GetTimestamp();
            var window = reader.Read(version, offset, size);
            var time = Stopwatch.GetTimestamp() - start;
            if (isOver())
                break;
            times.Add(time);
            smallest = Math.Min(smallest, window.Rows.Length);
        }

        if (times.Count == 0)
            return new Metrics { ["reads"] = 0, ["window_rows"] = 0, ["p95_ms"] = 0.0 };
        var (p95, median, max) = Measure.Spread(times);
        return new Metrics
        {
            ["reads"] = times.Count, ["window_rows"] = smallest, ["p95_ms"] = p95, ["median_ms"] = median, ["max_ms"] = max,
        };
    }

    /// <summary>SplitMix64: the same offsets in every run.</summary>
    private static int[] Offsets(int count, int last)
    {
        var state = 20_261_224UL;
        var offsets = new int[count];
        for (var at = 0; at < count; at++)
        {
            state += 0x9E37_79B9_7F4A_7C15;
            var value = state;
            value = (value ^ (value >> 30)) * 0xBF58_476D_1CE4_E5B9;
            value = (value ^ (value >> 27)) * 0x94D0_49BB_1331_11EB;
            offsets[at] = (int)((value ^ (value >> 31)) % ((ulong)last + 1));
        }

        return offsets;
    }

    /// <summary>One proof for each of the first <paramref name="count"/> rows.</summary>
    private static string[] RowProofs(LogVersion version, int count)
    {
        var window = new WindowReader().Read(version, 0, count);
        return [.. window.Commits.Zip(window.Rows, (commit, row) =>
        {
            var proof = new Proof();
            proof.Add(commit, row);
            return proof.Hex();
        })];
    }

    // S10

    /// <summary>Cuts git's output into its NUL-ended records. A record can be spread over any number of chunks.</summary>
    private sealed class RecordCutter
    {
        private readonly MemoryStream _pending = new();

        public void Cut(ReadOnlySpan<byte> chunk, ChannelWriter<GitRunner.Line> writer)
        {
            while (chunk.IndexOf((byte)0) is >= 0 and var end)
            {
                if (_pending.Length == 0)
                {
                    writer.TryWrite(new GitRunner.Line(GitRunner.LineSource.Stdout, Encoding.UTF8.GetString(chunk[..end])));
                }
                else
                {
                    _pending.Write(chunk[..end]);
                    Flush(writer);
                }

                chunk = chunk[(end + 1)..];
            }

            _pending.Write(chunk);
        }

        /// <summary>The last record, when git ended without its NUL.</summary>
        public void Flush(ChannelWriter<GitRunner.Line> writer)
        {
            if (_pending.Length == 0)
                return;
            var record = _pending.GetBuffer().AsSpan(0, (int)_pending.Length);
            writer.TryWrite(new GitRunner.Line(GitRunner.LineSource.Stdout, Encoding.UTF8.GetString(record)));
            _pending.SetLength(0);
        }
    }

    /// <summary><c>GitRunner.StreamAsync</c> with the core behind it. Git's stderr lines are left out: nobody reads them
    /// here.</summary>
    private static IAsyncEnumerable<GitRunner.Line> CoreLines(GitCommand command)
    {
        // Used by one callback at a time: the items come one after another, the end behind them.
        var cutter = new RecordCutter();
        return Core.StreamAsync<GitRunner.Line>(
            new CoreRequest { GitStream = command }.Message(),
            (item, writer) =>
            {
                if (item.Decode(CoreJson.Default.OutputItem).Stdout is { } span)
                    cutter.Cut(item.Bytes.Slice(span[0], span[1]), writer);
            },
            (_, writer) => cutter.Flush(writer));
    }

    public static async Task<Metrics> S10Async(Side side, string repo)
    {
        var git = await Git.OpenAsync(repo).ConfigureAwait(false);
        git.WarmUp();
        var arguments = LogReader.ArgumentsFor([], [], order: LogReader.Order.Date);
        var commits = new List<Commit>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var start = Stopwatch.GetTimestamp();
        var lines = side == Side.Rust
            ? CoreLines(git.Command(arguments))
            : git.Runner.StreamAsync(arguments, git.Cwd, git.Environment, delimiter: 0);
        await foreach (var line in lines.ConfigureAwait(false))
        {
            if (line.Source == GitRunner.LineSource.Stdout && LogParser.Parse(line.Text, names) is { } commit)
                commits.Add(commit);
        }

        var total = Measure.MsSince(start);
        var metrics = Measure.Costs();
        var proof = new Proof();
        foreach (var commit in commits)
            proof.Add(commit);
        metrics["lines"] = commits.Count;
        metrics["total_ms"] = total;
        metrics["result_hash"] = proof.Hex();
        return metrics;
    }
}
