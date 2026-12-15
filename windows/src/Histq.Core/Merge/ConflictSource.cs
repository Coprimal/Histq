// Loads one conflicted path for the conflict editor: which index stages exist (`git ls-files -u`), their bytes (`:1`
// base, `:2` A, `:3` B) and the A/B labels the caller supplies (RepoState knows them, swapped during a rebase). Both
// sides present gives a text merge (add/add has no base) unless a stage holds a NUL byte (binary: a take A / take B
// chooser); a side missing gives the keep/delete chooser. With a size limit, a stage over it is not read at all (its
// size comes from `git cat-file -s`): the chooser reads the kept stage when clicked.
// Ported from ConflictSource.swift at d4011a0.
using System.Text;

namespace Histq.Core;

/// <summary>The names shown on panes A and B (e.g. a branch name; during a rebase A = upstream, B = the commit being
/// replayed). Raw, as git gives them: sanitize them for display.</summary>
public sealed record ConflictLabels(string A, string B);

public enum ConflictSourceErrorKind
{
    /// <summary>The path has no unmerged index entries.</summary>
    NotConflicted,

    /// <summary><c>git cat-file -s</c> printed no size for a stage's blob.</summary>
    UnreadableSize,
}

/// <summary>A conflicted path could not be loaded. Equal when the kind and value are equal.</summary>
public sealed class ConflictSourceError(ConflictSourceErrorKind kind, string value)
    : Exception(MessageFor(kind, value)), IEquatable<ConflictSourceError>
{
    public ConflictSourceErrorKind Kind { get; } = kind;

    /// <summary>The path (<see cref="ConflictSourceErrorKind.NotConflicted"/>) or the object id, raw (sanitize it for
    /// display).</summary>
    public string Value { get; } = value;

    public bool Equals(ConflictSourceError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as ConflictSourceError);

    public override int GetHashCode() => HashCode.Combine(Kind, StringComparer.Ordinal.GetHashCode(Value));

    private static string MessageFor(ConflictSourceErrorKind kind, string value) => kind switch
    {
        ConflictSourceErrorKind.NotConflicted => $"{DisplayText.Sanitize(value)} has no conflict.",
        _ => $"git gave no size for the object {DisplayText.Sanitize(value)}.",
    };
}

/// <summary>What a conflicted path holds.</summary>
public abstract record ConflictContent
{
    private ConflictContent()
    {
    }

    /// <summary>Both sides have the file (UU, or AA with <paramref name="Base"/> null): the 3-way editor.</summary>
    public sealed record Text(byte[]? Base, byte[] A, byte[] B) : ConflictContent;

    /// <summary>Both sides have the file but a stage contains a NUL byte (treated as binary): no line merge, a take A /
    /// take B chooser.</summary>
    public sealed record Binary(byte[]? Base, byte[] A, byte[] B) : ConflictContent;

    /// <summary>At least one side deleted the file (UD, DU, AU, UA, DD): a keep/delete chooser. Null = absent on that
    /// side.</summary>
    public sealed record ModifyDelete(byte[]? Base, byte[]? A, byte[]? B) : ConflictContent;

    /// <summary>A stage is over the size limit (<paramref name="Size"/> in bytes, the largest stage's): no stage was
    /// read. <paramref name="Stages"/> holds the stage numbers that exist (1 base, 2 A, 3 B), so the chooser knows
    /// whether a side deleted the file.</summary>
    public sealed record TooLarge(long Size, IReadOnlySet<int> Stages) : ConflictContent;
}

/// <summary>One conflicted path, loaded.</summary>
/// <param name="Path">Root-relative, raw.</param>
public sealed record ConflictSource(string Path, ConflictLabels Labels, ConflictContent Content)
{
    /// <summary>The 3-way merge for a text conflict; null for binary, modify/delete and too large.</summary>
    public ThreeWayMerge? Merge() => Content is ConflictContent.Text text ? new ThreeWayMerge(text.Base, text.A, text.B) : null;

    /// <summary>
    /// Reads the stages of <paramref name="path"/> (root-relative; <paramref name="cwd"/> is the worktree's top level).
    /// <paramref name="env"/> must be the read environment for <paramref name="cwd"/>. <paramref name="sizeLimit"/>: when
    /// a stage is larger (bytes), no stage is read and the content is <see cref="ConflictContent.TooLarge"/>; the sizes
    /// are read first. Throws <see cref="ConflictSourceError"/> (no unmerged entry, a size git did not give) and
    /// <see cref="GitError"/>.
    /// </summary>
    public static async Task<ConflictSource> LoadAsync(
        string path, ConflictLabels labels, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        long? sizeLimit = null, CancellationToken ct = default)
    {
        var result = await runner.RunAsync(StagesArguments(path), cwd, env, ct: ct).ConfigureAwait(false);
        var objects = ParseStageObjects(result.Stdout, path);
        if (objects.Count == 0)
        {
            throw new ConflictSourceError(ConflictSourceErrorKind.NotConflicted, path);
        }

        var stages = objects.Keys.ToHashSet();
        if (sizeLimit is { } limit)
        {
            var size = await LargestSizeAsync(objects.Values, runner, cwd, env, ct).ConfigureAwait(false);
            if (size > limit)
            {
                return new ConflictSource(path, labels, new ConflictContent.TooLarge(size, stages));
            }
        }

        async Task<byte[]?> BlobAsync(int stage)
        {
            if (!stages.Contains(stage))
            {
                return null;
            }

            ct.ThrowIfCancellationRequested();
            return await StageAsync(stage, path, runner, cwd, env, ct).ConfigureAwait(false);
        }

        var @base = await BlobAsync(1).ConfigureAwait(false);
        var a = await BlobAsync(2).ConfigureAwait(false);
        var b = await BlobAsync(3).ConfigureAwait(false);
        if (a is not null && b is not null)
        {
            var isBinary = new[] { @base, a, b }.Any(blob => blob is not null && Array.IndexOf(blob, (byte)0) >= 0);
            ConflictContent content = isBinary
                ? new ConflictContent.Binary(@base, a, b)
                : new ConflictContent.Text(@base, a, b);
            return new ConflictSource(path, labels, content);
        }

        return new ConflictSource(path, labels, new ConflictContent.ModifyDelete(@base, a, b));
    }

    /// <summary>The bytes of stage <paramref name="stage"/> (1 base, 2 A, 3 B) of <paramref name="path"/>: what a
    /// too-large conflict's chooser keeps. Throws when git can't read it (never null: a missing side is not an empty
    /// file).</summary>
    public static Task<byte[]> StageAsync(
        int stage, string path, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        DiffReader.FileAsync($":{stage}", path, runner, cwd, env, ct);

    /// <summary>The largest of the blobs' sizes (<c>git cat-file -s</c>, one per blob, run together). A failed read
    /// throws: a size taken as 0 would let a huge file through the limit.</summary>
    private static async Task<long> LargestSizeAsync(
        IEnumerable<string> objects, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        var sizes = await Task.WhenAll(objects.Select(async @object =>
        {
            var result = await runner.RunAsync(["cat-file", "-s", @object], cwd, env, ct: ct).ConfigureAwait(false);
            return long.TryParse(result.Text.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var size)
                ? size
                : throw new ConflictSourceError(ConflictSourceErrorKind.UnreadableSize, @object);
        })).ConfigureAwait(false);
        return sizes.Max();
    }

    internal static string[] StagesArguments(string path) => ["--literal-pathspecs", "ls-files", "-u", "-z", "--", path];

    /// <summary>Each stage of <paramref name="path"/> in <c>ls-files -u -z</c> output
    /// (<c>&lt;mode&gt; &lt;object&gt; &lt;stage&gt;\t&lt;path&gt;\0</c>) and its blob's object id.</summary>
    internal static Dictionary<int, string> ParseStageObjects(byte[] data, string path)
    {
        var objects = new Dictionary<int, string>();
        var pathBytes = Encoding.UTF8.GetBytes(path);
        foreach (var field in GitInvocation.SplitOnNul(data))
        {
            var record = field.Span;
            var tab = record.IndexOf((byte)'\t');
            // Bytes: a directory pathspec also lists its files.
            if (tab < 0 || !record[(tab + 1)..].SequenceEqual(pathBytes))
            {
                continue;
            }

            var fields = Encoding.UTF8.GetString(record[..tab]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 3 && int.TryParse(
                    fields[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                    out var stage))
            {
                objects[stage] = fields[1];
            }
        }

        return objects;
    }
}
