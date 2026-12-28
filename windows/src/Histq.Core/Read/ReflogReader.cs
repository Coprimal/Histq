// Reads HEAD's reflog (`git log -g HEAD`): every move of HEAD, newest first, with the commit it moved to, so a commit
// that no branch holds any more (after a reset or an amend) can still be found. The Rust core
// (core/histq-core/src/read/refs.rs) runs git and parses its output; this makes the entries of the result.
using PackedRange = Histq.Core.LogReader.PackedRange;

namespace Histq.Core;

/// <summary>One entry of HEAD's reflog. <paramref name="Action"/> and <paramref name="Message"/> come from the repo and
/// are untrusted (kept raw here; the UI sanitizes them).</summary>
/// <param name="Index">The entry's position: <c>HEAD@{index}</c>. A commit can show in several entries, so this is the
/// id.</param>
/// <param name="Hash">The commit HEAD moved to.</param>
/// <param name="Action">What moved HEAD: <c>checkout</c>, <c>commit</c>, <c>commit (amend)</c>, <c>reset</c>,
/// <c>rebase (finish)</c>...; empty when the entry has no <c>&lt;action&gt;: </c> prefix.</param>
/// <param name="Message">The rest of the reflog subject: <c>moving from main to feature</c>, the commit's
/// subject.</param>
/// <param name="Date">When HEAD moved.</param>
public sealed record ReflogEntry(int Index, string Hash, string Action, string Message, DateTimeOffset Date)
{
    public int Id => Index;
}

public static class ReflogReader
{
    /// <summary>
    /// HEAD's reflog, newest first. <paramref name="env"/> must be the read environment built by
    /// <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws <see cref="GitError"/>,
    /// and <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled (git is killed).
    /// </summary>
    public static Task<IReadOnlyList<ReflogEntry>> ReadAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        CoreReads.RunAsync("reflog.read", git => new { git }, Unpack, runner, cwd, env, ct);

    private static IReadOnlyList<ReflogEntry> Unpack(CoreView reply)
    {
        const int headerSize = 8;
        const int entrySize = 40;
        var entries = new ReflogEntry[reply.Read<int>(0)];
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = reply.Read<PackedEntry>(headerSize + (i * entrySize));
            entries[i] = new ReflogEntry(
                (int)entry.Index, reply.Text(entry.Hash), reply.Text(entry.Action), reply.Text(entry.Message),
                ReadParsing.UnixDate(entry.Time));
        }

        return entries;
    }

    /// <summary>An entry of <c>REFLOG</c> of histq_core.h.</summary>
    private readonly record struct PackedEntry(
        long Time, long Index, PackedRange Hash, PackedRange Action, PackedRange Message);
}
