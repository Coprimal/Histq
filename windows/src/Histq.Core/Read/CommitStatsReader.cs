// Reads the files a set of commits changed with their line counts (`git log --numstat`), in one git call, for AI Catch
// Up's commit list. Totals are left to the caller, which sums them after its `.aiignore` filter. The Rust core
// (core/histq-core/src/read/stats.rs) runs git and parses its output; this makes the records of the result.
using PackedRange = Histq.Core.LogReader.PackedRange;

namespace Histq.Core;

/// <summary>The files one commit changed against its first parent (the empty tree for a root commit), with their line
/// counts. Paths come from the repo and are untrusted. A merge lists no files.</summary>
public sealed record CommitStats
{
    public CommitStats(IReadOnlyList<File>? files = null, bool isMerge = false)
    {
        Files = files ?? [];
        IsMerge = isMerge;
    }

    public IReadOnlyList<File> Files { get; init; }

    /// <summary>The commit has 2 or more parents (git prints no stats for it).</summary>
    public bool IsMerge { get; init; }

    /// <summary>One changed file.</summary>
    /// <param name="Path">Root-relative; a rename's new path.</param>
    /// <param name="OldPath">The path before this commit renamed the file; null otherwise.</param>
    /// <param name="Added">Lines added; 0 for a binary file.</param>
    /// <param name="Deleted">Lines deleted; 0 for a binary file.</param>
    /// <param name="IsBinary">git counted no lines (<c>-\t-</c>).</param>
    public sealed record File(string Path, string? OldPath, int Added, int Deleted, bool IsBinary);

    public bool Equals(CommitStats? other) =>
        other is not null && IsMerge == other.IsMerge && Files.SequenceEqual(other.Files);

    public override int GetHashCode() => HashCode.Combine(IsMerge, Files.Count);
}

public static class CommitStatsReader
{
    /// <summary>The stats of <paramref name="hashes"/>, keyed by full hash. A hash that is not 4 to 64 hex digits is not
    /// passed to git, and one whose commit is missing has no entry. <paramref name="env"/> must be the read environment
    /// built by <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws
    /// <see cref="GitError"/>.</summary>
    public static async Task<IReadOnlyDictionary<string, CommitStats>> ReadAsync(
        IReadOnlyList<string> hashes, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        // No git would run either, but also none of the checks before one.
        if (!hashes.Any(GitOperations.IsObjectID))
            return new Dictionary<string, CommitStats>(StringComparer.Ordinal);
        return await CoreReads.RunAsync("commit_stats.read", git => new { git, hashes }, Unpack, runner, cwd, env, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The commits of a whole output of the read's git.</summary>
    internal static Dictionary<string, CommitStats> Parse(ReadOnlySpan<byte> output) =>
        NativeCore.Call("""{"commit_stats.parse":{}}"""u8, output, Unpack);

    private static Dictionary<string, CommitStats> Unpack(CoreView reply)
    {
        const int headerSize = 8;
        const int commitSize = 20;
        const int fileSize = 40;
        var count = reply.Read<int>(0);
        var result = new Dictionary<string, CommitStats>(count, StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var commit = reply.Read<PackedCommit>(headerSize + (i * commitSize));
            CommitStats.File[] files = commit.Files.Count == 0 ? [] : new CommitStats.File[commit.Files.Count];
            for (var f = 0; f < files.Length; f++)
            {
                var file = reply.Read<PackedFile>(commit.Files.Start + (f * fileSize));
                // Too many lines to count here are none, as in a binary file.
                var added = (file.Flags & 1) != 0 ? null : CoreReads.Int32(file.Added);
                var deleted = (file.Flags & 2) != 0 ? null : CoreReads.Int32(file.Deleted);
                files[f] = new CommitStats.File(
                    reply.Text(file.Path), reply.TextOrNull(file.OldPath), added ?? 0, deleted ?? 0,
                    IsBinary: added is null || deleted is null);
            }

            result[reply.Text(commit.Hash)] = new CommitStats(files, isMerge: commit.IsMerge != 0);
        }

        return result;
    }

    /// <summary>A commit of <c>COMMIT_STATS</c> of histq_core.h.</summary>
    private readonly record struct PackedCommit(PackedRange Hash, PackedRange Files, uint IsMerge);

    private readonly record struct PackedFile(
        long Added, long Deleted, PackedRange Path, PackedRange OldPath, uint Flags, uint Zero);
}
