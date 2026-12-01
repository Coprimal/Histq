// Reads HEAD's reflog (`git log -g HEAD`): every move of HEAD, newest first, with the commit it moved to, so a commit
// that no branch holds any more (after a reset or an amend) can still be found. Ported from ReflogReader.swift at
// 52c12c9.
using System.Text;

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
    /// <summary>One NUL-ended record per entry: the hash, the selector and the reflog subject, <c>\x1f</c>-separated.
    /// With <c>--date=unix</c> the selector holds the entry's time instead of its index
    /// (<c>HEAD@{1767301200}</c>).</summary>
    public static IReadOnlyList<string> Arguments { get; } =
    [
        "log", "-g", "-z", "--no-show-signature", "--date=unix", "--format=%H%x1f%gd%x1f%gs",
        "--end-of-options", "HEAD", "--",
    ];

    /// <summary>
    /// HEAD's reflog, newest first. <paramref name="env"/> must be the read environment built by
    /// <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws <see cref="GitError"/>,
    /// and <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled (git is killed).
    /// </summary>
    public static async Task<IReadOnlyList<ReflogEntry>> ReadAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        Parse((await runner.RunAsync(Arguments, cwd, env, ct: ct).ConfigureAwait(false)).Stdout);

    /// <summary>A record without a hash or a time is skipped (its position still counts as an index); the subject is
    /// the last field, so a stray <c>\x1f</c> in it stays.</summary>
    internal static IReadOnlyList<ReflogEntry> Parse(byte[] output)
    {
        var entries = new List<ReflogEntry>();
        var records = ReadParsing.Split<byte>(output, 0);
        for (var index = 0; index < records.Count; index++)
        {
            var fields = ReadParsing.SplitText(
                Encoding.UTF8.GetString(output.AsSpan(records[index])), '\u001F', maxSplits: 2, omitEmpty: false);
            if (fields.Count != 3 || !LogParser.IsHash(fields[0]) || !fields[1].EndsWith('}'))
            {
                continue;
            }

            var open = fields[1].LastIndexOf('{');
            if (open < 0 || ReadParsing.Seconds(fields[1].AsSpan()[(open + 1)..^1]) is not { } time)
            {
                continue;
            }

            var subject = fields[2];
            var colon = subject.IndexOf(": ", StringComparison.Ordinal);
            entries.Add(new ReflogEntry(
                index, fields[0], colon < 0 ? "" : subject[..colon], colon < 0 ? subject : subject[(colon + 2)..],
                ReadParsing.UnixDate(time)));
        }

        return entries;
    }
}
