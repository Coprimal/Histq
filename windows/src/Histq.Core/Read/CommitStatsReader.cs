// Reads the files a set of commits changed with their line counts (`git log --numstat`), in one git call, for AI Catch
// Up's commit list. Totals are left to the caller, which sums them after its `.aiignore` filter. Ported from
// CommitStatsReader.swift at ee39bcc.
using System.Text;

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
    /// <summary>
    /// The hashes come on stdin, one per line; <c>--no-walk=unsorted</c> shows exactly them, in that order.
    /// <c>--ignore-missing</c> (before <c>--stdin</c>, or git ignores it) skips a hash whose object is gone instead of
    /// failing the whole read. <c>--root</c> shows a root commit's files even with <c>log.showRoot=false</c>, <c>-M</c>
    /// finds renames whatever <c>diff.renames</c> says (a rename counts its changed lines only). <c>-z</c> ends every
    /// record and field with NUL: a commit is <c>\x1e&lt;hash&gt;\x1f&lt;parents&gt;\0</c>, then (after a <c>\n</c>
    /// before the first one) one entry per file: <c>added\tdeleted\tpath\0</c>, <c>-\t-\tpath\0</c> for a binary file,
    /// and <c>added\tdeleted\t\0old\0new\0</c> for a rename.
    /// </summary>
    public static readonly IReadOnlyList<string> Arguments =
    [
        "log", "--ignore-missing", "--no-walk=unsorted", "--stdin", "--no-ext-diff", "--no-textconv", "--root",
        "-M", "--numstat", "-z", "--format=%x1e%H%x1f%P",
    ];

    /// <summary>The stats of <paramref name="hashes"/>, keyed by full hash. A hash that is not 4 to 64 hex digits is not
    /// passed to git, and one whose commit is missing has no entry. <paramref name="env"/> must be the read environment
    /// built by <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws
    /// <see cref="GitError"/>.</summary>
    public static async Task<IReadOnlyDictionary<string, CommitStats>> ReadAsync(
        IReadOnlyList<string> hashes, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        var revisions = hashes.Where(GitOperations.IsObjectID).ToList();
        if (revisions.Count == 0)
            return new Dictionary<string, CommitStats>(StringComparer.Ordinal);
        var input = Encoding.UTF8.GetBytes(string.Concat(revisions.Select(revision => revision + "\n")));
        var result = await runner.RunAsync(Arguments, cwd, env, stdin: input, ct: ct).ConfigureAwait(false);
        return Parse(result.Stdout);
    }

    /// <summary>The commits of a whole output, read one NUL-separated token at a time. A token starting with
    /// <c>\x1e</c> opens a commit, except while a rename's two paths are still coming (a path may start with <c>\x1e</c>
    /// too). Fields are split on bytes, then each one decoded as UTF-8, so a path is kept exactly as git wrote
    /// it.</summary>
    internal static Dictionary<string, CommitStats> Parse(ReadOnlySpan<byte> output)
    {
        var result = new Dictionary<string, CommitStats>(StringComparer.Ordinal);
        string? hash = null;
        var files = new List<CommitStats.File>();
        var isMerge = false;
        // A rename's counts whose old and new paths are still coming, and the paths read.
        (int? Added, int? Deleted)? rename = null;
        var paths = new List<string>();

        void Close()
        {
            if (hash is not null)
                result[hash] = new CommitStats(files, isMerge);
        }

        var rest = output;
        while (true)
        {
            var end = rest.IndexOf((byte)0);
            var token = end < 0 ? rest : rest[..end];
            if (rename is { } counts)
            {
                paths.Add(Decode(token));
                if (paths.Count == 2)
                {
                    files.Add(File(paths[1], paths[0], counts.Added, counts.Deleted));
                    rename = null;
                }
            }
            else if (token.Length > 0 && token[0] == 0x1E)
            {
                Close();
                var fields = token[1..];
                var separator = fields.IndexOf((byte)0x1F);
                hash = Decode(separator < 0 ? fields : fields[..separator]);
                var parents = separator < 0 ? [] : Decode(fields[(separator + 1)..])
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                files = [];
                isMerge = parents.Length >= 2;
            }
            else
            {
                var entry = token;
                while (entry.Length > 0 && entry[0] == 0x0A)
                    entry = entry[1..];
                var firstTab = entry.IndexOf((byte)'\t');
                var secondTab = firstTab < 0 ? -1 : entry[(firstTab + 1)..].IndexOf((byte)'\t');
                if (hash is not null && secondTab >= 0)
                {
                    secondTab += firstTab + 1;
                    var added = ReadParsing.Integer(Decode(entry[..firstTab]));
                    var deleted = ReadParsing.Integer(Decode(entry[(firstTab + 1)..secondTab]));
                    var path = entry[(secondTab + 1)..];
                    if (path.IsEmpty)
                    {
                        rename = (added, deleted);
                        paths = [];
                    }
                    else
                    {
                        files.Add(File(Decode(path), null, added, deleted));
                    }
                }
            }

            if (end < 0)
                break;
            rest = rest[(end + 1)..];
        }

        Close();
        return result;
    }

    /// <summary>Swift's <c>String(decoding:as: UTF8.self)</c>: invalid bytes become U+FFFD.</summary>
    private static string Decode(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);

    private static CommitStats.File File(string path, string? oldPath, int? added, int? deleted) =>
        new(path, oldPath, added ?? 0, deleted ?? 0, IsBinary: added is null || deleted is null);
}
