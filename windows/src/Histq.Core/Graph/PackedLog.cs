// The commits of a caller's log as the Rust core takes them: by position (HISTORY of histq_core.h) for the questions
// about a whole log, by hash (COMMIT_IDS) for the graph and the tips.
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Histq.Core;

/// <summary><c>HISTORY</c>: the parents of every commit as positions in the log, then the positions a question asks
/// about.</summary>
internal sealed class PackedHistory
{
    /// <summary>The number of commits, where each one's parents start and where the last one's end, then the
    /// parents.</summary>
    private int[] _numbers;

    private int _length;

    private readonly int _count;

    private PackedHistory(int count)
    {
        _count = count;
        // A fourth of the commits as merges, and the usual few tips.
        _numbers = GC.AllocateUninitializedArray<int>(checked(2 + count + count + (count / 4) + 64));
        _numbers[0] = count;
        _numbers[1] = 0;
        _length = count + 2;
    }

    /// <summary>
    /// The history of <paramref name="commits"/>; null once <paramref name="ct"/> is cancelled, which is looked at every
    /// 65,536 commits. <paramref name="index"/> is each hash's position in <paramref name="commits"/>; a wrong one counts
    /// as a commit outside the log. The commits before <paramref name="from"/> get no parents, for a question that does
    /// not reach them.
    /// </summary>
    public static PackedHistory? Of(
        IReadOnlyList<Commit> commits, IReadOnlyDictionary<string, int> index, int from = 0,
        CancellationToken ct = default)
    {
        var history = new PackedHistory(commits.Count);
        for (var position = 0; position < history._count; position++)
        {
            if ((position & 0xFFFF) == 0 && ct.IsCancellationRequested)
            {
                return null;
            }

            if (position >= from)
            {
                var parents = commits[position].Parents;
                for (var p = 0; p < parents.Count; p++)
                {
                    history.Add(parents[p], index);
                }
            }

            history._numbers[position + 2] = history._length - history._count - 2;
        }

        return history;
    }

    /// <summary>Adds the position of <paramref name="hash"/>: a commit of the question that follows the history. A hash
    /// outside the log, or null, is -1.</summary>
    public void Add(string? hash, IReadOnlyDictionary<string, int> index)
    {
        if (_length == _numbers.Length)
        {
            Array.Resize(ref _numbers, checked(_length * 2));
        }

        _numbers[_length++] = hash is not null && index.TryGetValue(hash, out var at) && at >= 0 && at < _count ? at : -1;
    }

    /// <summary>Sends it with a request whose JSON is <paramref name="request"/>.</summary>
    public T Ask<T>(ReadOnlySpan<byte> request, Func<CoreView, T> read) =>
        NativeCore.Call(request, MemoryMarshal.AsBytes(_numbers.AsSpan(0, _length)), read);
}

/// <summary>Writes hashes as <c>ID</c>s. The tests have commits named "h3", so an id is any text.</summary>
internal static class PackedIds
{
    public static void WriteNumber(this ArrayBufferWriter<byte> bytes, int number)
    {
        BinaryPrimitives.WriteInt32LittleEndian(bytes.GetSpan(sizeof(int)), number);
        bytes.Advance(sizeof(int));
    }

    public static void WriteId(this ArrayBufferWriter<byte> bytes, string id)
    {
        var span = bytes.GetSpan(sizeof(int) + Encoding.UTF8.GetMaxByteCount(id.Length));
        var length = Encoding.UTF8.GetBytes(id, span[sizeof(int)..]);
        BinaryPrimitives.WriteInt32LittleEndian(span, length);
        bytes.Advance(sizeof(int) + length);
    }

    /// <summary><c>COMMIT_IDS</c> of <paramref name="commits"/> from <paramref name="start"/> up to
    /// <paramref name="end"/>.</summary>
    public static void WriteCommits(this ArrayBufferWriter<byte> bytes, IReadOnlyList<Commit> commits, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            var commit = commits[i];
            var parents = commit.Parents;
            bytes.WriteNumber(parents.Count);
            bytes.WriteId(commit.Hash);
            for (var p = 0; p < parents.Count; p++)
            {
                bytes.WriteId(parents[p]);
            }
        }
    }
}
