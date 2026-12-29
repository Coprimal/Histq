// Builds a patch for selected lines of a FileDiff and applies it to the index or the working tree: stage (an unstaged
// diff onto the index), unstage (a staged diff out of the index), discard (an unstaged diff out of the working tree),
// revert (a commit's diff out of the working tree). The Rust core (core/histq-core/src/diff/patch.rs) makes the patch and
// runs git.
using System.Runtime.InteropServices;
using PackedFile = Histq.Core.DiffReader.PackedFile;
using PackedHunk = Histq.Core.DiffReader.PackedHunk;
using PackedLine = Histq.Core.DiffReader.PackedLine;
using PackedRange = Histq.Core.LogReader.PackedRange;

namespace Histq.Core;

public static class PatchBuilder
{
    public enum Action
    {
        /// <summary>Applies selected lines of an unstaged diff (index → working tree) to the index.</summary>
        Stage,

        /// <summary>Removes selected lines of a staged diff (HEAD → index) from the index.</summary>
        Unstage,

        /// <summary>Reverts selected lines of an unstaged diff in the working tree.</summary>
        Discard,

        /// <summary>
        /// Reverts selected lines of a commit's diff in the working tree: always the lines alone (a plain modification
        /// header), never the commit's add, delete or rename of the file.
        /// </summary>
        Revert,
    }

    /// <summary>Why no patch was built.</summary>
    public enum BuildErrorKind
    {
        /// <summary>Binary files have no lines to select.</summary>
        BinaryFile,

        /// <summary>A merge's combined diff is read-only.</summary>
        CombinedDiff,

        /// <summary>A diff read with whitespace ignored is read-only: its lines need not match the file.</summary>
        WhitespaceFiltered,

        /// <summary>No added or removed line is selected (a mode-only change has none).</summary>
        EmptySelection,

        /// <summary>A hunk's line numbers are out of range: its rebuilt header would overflow.</summary>
        HunkOutOfRange,
    }

    /// <summary>A patch that cannot be built. Equal when the kind is equal.</summary>
    public sealed class BuildError(BuildErrorKind kind) : Exception(MessageFor(kind)), IEquatable<BuildError>
    {
        public BuildErrorKind Kind { get; } = kind;

        public bool Equals(BuildError? other) => other is not null && Kind == other.Kind;

        public override bool Equals(object? obj) => Equals(obj as BuildError);

        public override int GetHashCode() => Kind.GetHashCode();

        private static string MessageFor(BuildErrorKind kind) => kind switch
        {
            BuildErrorKind.BinaryFile => "A binary file has no lines to select.",
            BuildErrorKind.CombinedDiff => "A merge's combined diff is read-only.",
            BuildErrorKind.WhitespaceFiltered => "A diff read with whitespace ignored is read-only.",
            BuildErrorKind.HunkOutOfRange => "A hunk's line numbers are out of range.",
            _ => "No added or removed line is selected.",
        };
    }

    /// <summary>
    /// The patch that applies the selected added and removed lines of <paramref name="file"/> (ids from its hunks;
    /// context ids are ignored) for <paramref name="action"/>. When every changed line is selected the file's own header
    /// is kept (so a new, deleted, renamed or mode-changed file is staged or unstaged as a whole); otherwise the header
    /// is a plain modification of the path that exists on the side being patched. Throws <see cref="BuildError"/>.
    /// </summary>
    public static byte[] Patch(FileDiff file, IEnumerable<DiffLineID> selection, Action action)
    {
        var (diff, selected) = Pack(file, selection);
        try
        {
            return NativeCore.Call(
                CoreMessage.Request("patch.build", new { action = Name(action), selected }, diff),
                static reply => reply.Bytes.ToArray());
        }
        catch (CoreException error) when (KindOf(error) is { } kind)
        {
            throw new BuildError(kind);
        }
    }

    private static BuildErrorKind? KindOf(CoreException error) => error.Kind switch
    {
        "whitespace_filtered" => BuildErrorKind.WhitespaceFiltered,
        "combined_diff" => BuildErrorKind.CombinedDiff,
        "binary_file" => BuildErrorKind.BinaryFile,
        "hunk_out_of_range" => BuildErrorKind.HunkOutOfRange,
        "empty_selection" => BuildErrorKind.EmptySelection,
        _ => null,
    };

    /// <summary>The <c>ACTION</c> of histq_core.h.</summary>
    private static string Name(Action action) => action.ToString().ToLowerInvariant();

    /// <summary>The <c>DIFF</c> of histq_core.h with only <paramref name="file"/>, without what no patch is made of (the
    /// modes, the similarity and the sections), and then the places of the selected lines.</summary>
    private static (byte[] Diff, int[] Selected) Pack(FileDiff file, IEnumerable<DiffLineID> selection)
    {
        var lines = file.Hunks.SelectMany(hunk => hunk.Lines).ToList();
        const int hunksAt = DiffReader.PackedHeaderSize + PackedFile.Size;
        var linesAt = hunksAt + (file.Hunks.Count * PackedHunk.Size);
        var textsAt = linesAt + (lines.Count * PackedLine.Size);
        using var records = new MemoryStream();
        using var texts = new MemoryStream();
        void Put<T>(T record)
            where T : unmanaged => records.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in record)));
        PackedRange Text(byte[]? text)
        {
            if (text is null)
            {
                return default;
            }

            var range = new PackedRange(checked(textsAt + (int)texts.Length), text.Length);
            texts.Write(text);
            return range;
        }

        // One file.
        Put(1L);
        var flags = (file.IsBinary ? 2u : 0) | (file.IsCombined ? 4u : 0) | (file.IgnoresWhitespace ? 8u : 0);
        Put(new PackedFile(
            Text(file.OldPathBytes), Text(file.NewPathBytes), OldMode: default, NewMode: default, Text(file.Header),
            new PackedRange(hunksAt, file.Hunks.Count), Similarity: 0, (int)file.Change, flags));
        foreach (var hunk in file.Hunks)
        {
            Put(new PackedHunk(
                hunk.OldStart, hunk.OldCount, hunk.NewStart, hunk.NewCount, Section: default,
                new PackedRange(linesAt, hunk.Lines.Count), Columns: 0));
            linesAt += hunk.Lines.Count * PackedLine.Size;
        }

        foreach (var line in lines)
        {
            var known = (line.OldLine is null ? 0 : 1) | (line.NewLine is null ? 0 : 2) | (line.NoNewlineAtEnd ? 4 : 0);
            Put(new PackedLine(
                Text(line.Content), line.OldLine ?? 0, line.NewLine ?? 0, (byte)line.Kind, (byte)known, Zero: 0));
        }

        texts.WriteTo(records);
        var selectedAt = (int)records.Length;
        foreach (var id in selection)
        {
            Put(id);
        }

        return (records.ToArray(), [selectedAt, (int)records.Length - selectedAt]);
    }

    /// <summary>
    /// Applies <paramref name="patch"/> for <paramref name="action"/> with git apply. This is a write:
    /// <paramref name="env"/> must be the write environment (<c>GitInvocation.Environment(profile, base,
    /// Access.Write)</c>), and it takes the runner's <see cref="GitRunner.MutateAsync{T}"/> lane itself, so never call it
    /// from inside a lane body of the same runner (that deadlocks). As every write it has no timeout and is never killed:
    /// <paramref name="ct"/> cancels it only while it waits in the lane. Throws <see cref="GitError"/> when the patch does
    /// not apply (<see cref="GitErrorKind.IndexLock"/> when another git holds the index).
    /// </summary>
    public static Task ApplyAsync(
        byte[] patch, Action action, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        ApplyAsync(patch, action, [], "inside", runner, cwd, env, ct);

    /// <summary>
    /// <see cref="ApplyAsync(byte[], Action, GitRunner, string, IReadOnlyDictionary{string, string}, CancellationToken)"/>
    /// of <paramref name="patch"/> (built from <paramref name="file"/>), but refuses a file git could write outside the
    /// worktree through (<see cref="RepoPath.IsBelowLink"/>): Git for Windows takes a junction for a plain folder, so
    /// <c>git apply</c> of <c>junc/x</c> would change the file the junction points at. Its path and a rename's old path
    /// are checked in the lane, right before git starts. Throws <see cref="GitOperationError"/>
    /// (<see cref="GitOperationErrorKind.PathInsideLink"/>, the path) for such a file, and
    /// <see cref="GitOperationErrorKind.UnreadablePath"/> for a path that is not UTF-8
    /// (<see cref="RepoPath.DecodeListed"/>). The session's hunk and line writes go through this.
    /// </summary>
    public static async Task ApplyInsideAsync(
        FileDiff file, byte[] patch, Action action, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        var paths = new[] { file.NewPathBytes, file.OldPathBytes }.OfType<byte[]>()
            .Select(static path => RepoPath.DecodeListed(path)).ToList();
        await ApplyAsync(patch, action, paths, "refuse", runner, cwd, env, ct).ConfigureAwait(false);
    }

    private static Task ApplyAsync(
        byte[] patch, Action action, IReadOnlyList<string> paths, string links, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct) =>
        runner.MutateAsync(
            _ => CoreReads.RunAsync(
                "patch.apply",
                git => new { git, action = Name(action), paths, links, pathRules = RepoPath.Rules(PathFlavor.Host) },
                static _ => true, runner, cwd, env, CancellationToken.None, bytes: patch,
                mapError: static error => error.Kind == "path_inside_link"
                    ? new GitOperationError(GitOperationErrorKind.PathInsideLink, error.Fields<LinkFields>().Path)
                    : null),
            ct);

    private sealed record LinkFields(string Path);
}
