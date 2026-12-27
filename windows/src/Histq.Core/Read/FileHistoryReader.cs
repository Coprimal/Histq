// Reads the history of one file (`git log -- <path>`): the commits that changed it, newest first, each with the file's
// path at that commit. With `follow`, git follows the file across renames (`--follow`), so older commits carry the old
// path. Whole (`ReadAsync`) or streamed in pages (`PagesAsync`), so the first rows of a long history show before git
// has finished. The Rust core (core/histq-core/src/read/history.rs) runs git, parses its output and makes the pages;
// this makes the entries of them.
using System.Runtime.CompilerServices;
using PackedRange = Histq.Core.LogReader.PackedRange;

namespace Histq.Core;

/// <summary>One commit of a file's history. Text fields come from the repo and are untrusted.</summary>
/// <param name="Path">The file's path at this commit (root-relative).</param>
/// <param name="OldPath">The path before this commit renamed or copied the file; null otherwise.</param>
/// <param name="Status">git's status letter for the file in this commit (<c>A</c>, <c>M</c>, <c>D</c>, <c>R</c>,
/// <c>C</c>, <c>T</c>); null when git listed none (a merge).</param>
public sealed record FileHistoryEntry(Commit Commit, string Path, string? OldPath, char? Status)
{
    public string Id => Commit.Hash;
}

public static class FileHistoryReader
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The commits of <paramref name="revision"/> (HEAD when null) that changed <paramref name="path"/>
    /// (root-relative), newest first. <paramref name="env"/> must be the read environment built by
    /// <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws <see cref="GitError"/>,
    /// and <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled (git is killed).
    /// </summary>
    public static async Task<IReadOnlyList<FileHistoryEntry>> ReadAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, string? revision = null,
        bool follow = false, CancellationToken ct = default)
    {
        var entries = new List<FileHistoryEntry>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        await CoreReads.RunAsync(
            "file_history.pages", git => Request(git, path, revision, follow, int.MaxValue, DefaultInterval),
            _ => true, runner, cwd, env, ct, item => entries.AddRange(Unpack(item, names))).ConfigureAwait(false);
        return entries;
    }

    /// <summary>
    /// <see cref="ReadAsync"/>'s entries as git writes them, in pages: the first once <paramref name="firstPage"/>
    /// entries are parsed or <paramref name="interval"/> (100 ms when null) has passed since the start with at least
    /// one, then the entries parsed since the last page once <paramref name="interval"/> has passed since it (checked as
    /// each entry completes), the rest at the end; none has more than 8192 entries. An empty history yields no page;
    /// each page is a new list. git starts on the first <c>MoveNextAsync</c>. The enumeration throws <see cref="GitError"/>
    /// when git fails. Ending the enumeration early stops git; cancelling <paramref name="ct"/> stops it too and throws
    /// <see cref="OperationCanceledException"/> (the last, partial page is never yielded then).
    /// </summary>
    public static async IAsyncEnumerable<IReadOnlyList<FileHistoryEntry>> PagesAsync(
        string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, string? revision = null,
        bool follow = false, int firstPage = 200, TimeSpan? interval = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var pages = CoreReads.StreamAsync<IReadOnlyList<FileHistoryEntry>>(
            "file_history.pages",
            git => Request(git, path, revision, follow, Math.Max(firstPage, 0), interval ?? DefaultInterval),
            (item, pages) => pages.TryWrite(Unpack(item, names)), runner, cwd, env, ct);
        await foreach (var page in pages.ConfigureAwait(false))
        {
            yield return page;
        }
    }

    private static object Request(
        GitRunner.GitRequest git, string path, string? revision, bool follow, int page, TimeSpan interval) =>
        new { git, path, revision, follow, page, firstMs = (long)Math.Ceiling(Math.Max(interval.TotalMilliseconds, 0)) };

    /// <param name="names">The names and emails the read has seen, see <see cref="LogReader.PackedCommits"/>.</param>
    private static FileHistoryEntry[] Unpack(CoreView item, Dictionary<string, string> names)
    {
        const int fileSize = 20;
        var commits = new LogReader.PackedCommits(item, names);
        var filesAt = item.Decode<HistoryItem>().Files[0];
        var entries = new FileHistoryEntry[commits.Count];
        for (var i = 0; i < entries.Length; i++)
        {
            var file = item.Read<PackedFile>(filesAt + (i * fileSize));
            entries[i] = new FileHistoryEntry(
                commits[i], item.Text(file.Path), item.TextOrNull(file.OldPath),
                file.Status == 0 ? null : (char)file.Status);
        }

        return entries;
    }

    /// <summary>Where <c>HISTORY_FILES</c> of histq_core.h start and how long they are.</summary>
    private sealed record HistoryItem(int[] Files);

    /// <summary>One of them.</summary>
    private readonly record struct PackedFile(PackedRange Path, PackedRange OldPath, uint Status);
}
