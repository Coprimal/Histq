// Builds a patch for selected lines of a FileDiff and applies it to the index or the working tree: stage (`apply
// --cached` of an unstaged diff), unstage (`apply --cached -R` of a staged diff), discard (`apply -R` of an unstaged
// diff), revert (`apply -R` of a commit's diff onto the working tree).
//
// The side the patch is applied to must stay exactly as git printed it, so unselected lines are rewritten by direction:
// forward (stage) drops unselected `+` lines and turns unselected `-` lines into context; reverse (unstage, discard)
// turns unselected `+` lines into context and drops unselected `-` lines. Within a change block the selected lines of
// the free side go next to the selected lines of the fixed side (after the last selected `-`, or before the first
// selected `+`), so a replaced line stays in place and a fixed-side line without a final newline stays last. Hunk
// headers are recomputed: the fixed side keeps its range, the other side is shifted by the size change of the hunks
// before it. Ported from PatchBuilder.swift (1-177) at fa39b0c; apply has no timeout (GitRunner's write policy), unlike
// the Mac's 60 s.
using System.Globalization;
using System.Text;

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
    /// The git arguments that apply a patch for <paramref name="action"/>. <c>--whitespace=nowarn</c>: a repo's
    /// <c>apply.whitespace=fix|error</c> must not alter or reject the patch.
    /// </summary>
    internal static IReadOnlyList<string> ApplyArguments(Action action) => action switch
    {
        Action.Stage => ["apply", "--cached", "--whitespace=nowarn"],
        Action.Unstage => ["apply", "--cached", "-R", "--whitespace=nowarn"],
        _ => ["apply", "-R", "--whitespace=nowarn"],
    };

    private static bool IsReverse(Action action) => action != Action.Stage;

    /// <summary>
    /// The patch that applies the selected added and removed lines of <paramref name="file"/> (ids from its hunks;
    /// context ids are ignored) for <paramref name="action"/>. When every changed line is selected the file's own header
    /// is kept (so a new, deleted, renamed or mode-changed file is staged or unstaged as a whole); otherwise the header
    /// is a plain modification of the path that exists on the side being patched. Throws <see cref="BuildError"/>.
    /// </summary>
    public static byte[] Patch(FileDiff file, IEnumerable<DiffLineID> selection, Action action)
    {
        if (file.IgnoresWhitespace)
        {
            throw new BuildError(BuildErrorKind.WhitespaceFiltered);
        }

        if (file.IsCombined)
        {
            throw new BuildError(BuildErrorKind.CombinedDiff);
        }

        if (file.IsBinary)
        {
            throw new BuildError(BuildErrorKind.BinaryFile);
        }

        var selected = selection.ToHashSet();
        var reverse = IsReverse(action);
        using var body = new MemoryStream();
        var delta = 0;
        for (var hunkIndex = 0; hunkIndex < file.Hunks.Count; hunkIndex++)
        {
            var hunk = file.Hunks[hunkIndex];
            if (Rewrite(hunk, hunkIndex, selected, reverse) is not { } lines)
            {
                continue;
            }

            var oldCount = lines.Count(line => line.Kind != DiffLineKind.Added);
            var newCount = lines.Count(line => line.Kind != DiffLineKind.Removed);
            // The fixed side keeps its range; the other side's "line before the hunk" moves by `delta`. Checked: the
            // starts come from git's output, and a wrapped number must never reach git apply.
            int oldStart;
            int newStart;
            try
            {
                checked
                {
                    if (reverse)
                    {
                        var before = (hunk.NewCount == 0 ? hunk.NewStart : hunk.NewStart - 1) - delta;
                        (oldStart, newStart) = (oldCount == 0 ? before : before + 1, hunk.NewStart);
                    }
                    else
                    {
                        var before = (hunk.OldCount == 0 ? hunk.OldStart : hunk.OldStart - 1) + delta;
                        (oldStart, newStart) = (hunk.OldStart, newCount == 0 ? before : before + 1);
                    }

                    delta += newCount - oldCount;
                }
            }
            catch (OverflowException)
            {
                throw new BuildError(BuildErrorKind.HunkOutOfRange);
            }
            body.Write(Encoding.ASCII.GetBytes(
                string.Create(CultureInfo.InvariantCulture, $"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@\n")));
            foreach (var line in lines)
            {
                body.WriteByte(line.Kind switch
                {
                    DiffLineKind.Context => (byte)' ',
                    DiffLineKind.Added => (byte)'+',
                    _ => (byte)'-',
                });
                body.Write(line.Content);
                body.WriteByte((byte)'\n');
                if (line.NoNewlineAtEnd)
                {
                    body.Write("\\ No newline at end of file\n"u8);
                }
            }
        }

        if (body.Length == 0)
        {
            throw new BuildError(BuildErrorKind.EmptySelection);
        }

        var whole = action != Action.Revert && file.ChangedLineIDs.All(selected.Contains);
        return [.. Header(file, whole, reverse), .. body.ToArray()];
    }

    /// <summary>
    /// Applies <paramref name="patch"/> for <paramref name="action"/> with git apply (patch on stdin). This is a write:
    /// <paramref name="env"/> must be the write environment (<c>GitInvocation.Environment(profile, base,
    /// Access.Write)</c>), and it takes the runner's <see cref="GitRunner.MutateAsync{T}"/> lane itself, so never call it
    /// from inside a lane body of the same runner (that deadlocks). As every write it has no timeout and is never killed:
    /// <paramref name="ct"/> cancels it only while it waits in the lane. Throws <see cref="GitError"/> when the patch does
    /// not apply (<see cref="GitErrorKind.IndexLock"/> when another git holds the index).
    /// </summary>
    public static Task ApplyAsync(
        byte[] patch, Action action, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default) =>
        runner.MutateAsync(_ => runner.RunAsync(ApplyArguments(action), cwd, env, patch), ct);

    /// <summary>
    /// <see cref="ApplyAsync(byte[], Action, GitRunner, string, IReadOnlyDictionary{string, string}, CancellationToken)"/>
    /// of <paramref name="patch"/> (built from <paramref name="file"/>) after refusing a file git could write outside the
    /// worktree through: its path and a rename's old path are checked with <see cref="RepoPath.IsBelowLink"/> against
    /// <paramref name="cwd"/> (Git for Windows takes a junction for a plain folder, so <c>git apply</c> of
    /// <c>junc/x</c> would change the file the junction points at). Throws <see cref="GitOperationError"/>
    /// (<see cref="GitOperationErrorKind.PathInsideLink"/>, the path) before git runs. The session's hunk and line
    /// writes go through this.
    /// </summary>
    public static async Task ApplyInsideAsync(
        FileDiff file, byte[] patch, Action action, GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env,
        CancellationToken ct = default)
    {
        foreach (var path in new[] { file.NewPath, file.OldPath })
        {
            if (path is not null && RepoPath.IsBelowLink(cwd, path))
            {
                throw new GitOperationError(GitOperationErrorKind.PathInsideLink, path);
            }
        }

        await ApplyAsync(patch, action, runner, cwd, env, ct).ConfigureAwait(false);
    }

    // Building.

    private sealed record Line(DiffLineKind Kind, byte[] Content, bool NoNewlineAtEnd);

    /// <summary>The hunk's lines for the selection, or null when no changed line of it is selected.</summary>
    private static List<Line>? Rewrite(DiffHunk hunk, int index, HashSet<DiffLineID> selection, bool reverse)
    {
        // The fixed side is the one the patch is applied to: the old side forward, the new side in reverse.
        var fixedKind = reverse ? DiffLineKind.Added : DiffLineKind.Removed;
        var output = new List<Line>();
        var anySelected = false;
        var position = 0;
        while (position < hunk.Lines.Count)
        {
            var current = hunk.Lines[position];
            if (!current.IsChange)
            {
                output.Add(new Line(DiffLineKind.Context, current.Content, current.NoNewlineAtEnd));
                position++;
                continue;
            }

            var end = position;
            while (end < hunk.Lines.Count && hunk.Lines[end].IsChange)
            {
                end++;
            }

            var fixedSide = new List<Line>();
            var free = new List<Line>();
            int? anchor = null;
            for (var offset = position; offset < end; offset++)
            {
                var line = hunk.Lines[offset];
                var selected = selection.Contains(new DiffLineID(index, offset));
                anySelected = anySelected || selected;
                if (line.Kind == fixedKind)
                {
                    // Forward: free lines go after the last selected `-`; reverse: before the first selected `+`.
                    if (selected && (!reverse || anchor is null))
                    {
                        anchor = reverse ? fixedSide.Count : fixedSide.Count + 1;
                    }

                    fixedSide.Add(new Line(selected ? line.Kind : DiffLineKind.Context, line.Content, line.NoNewlineAtEnd));
                }
                else if (selected)
                {
                    free.Add(new Line(line.Kind, line.Content, line.NoNewlineAtEnd));
                }
            }

            fixedSide.InsertRange(anchor ?? 0, free);
            output.AddRange(fixedSide);
            position = end;
        }

        if (!anySelected)
        {
            return null;
        }

        // Only the last line of a side may lack its newline: a free line that something follows on its side ends with
        // a newline instead (the fixed side's last line keeps its marker: nothing follows it).
        var oldFollows = false;
        var newFollows = false;
        for (var offset = output.Count - 1; offset >= 0; offset--)
        {
            var onOld = output[offset].Kind != DiffLineKind.Added;
            var onNew = output[offset].Kind != DiffLineKind.Removed;
            if (output[offset].NoNewlineAtEnd && ((onOld && oldFollows) || (onNew && newFollows)))
            {
                output[offset] = output[offset] with { NoNewlineAtEnd = false };
            }

            oldFollows = oldFollows || onOld;
            newFollows = newFollows || onNew;
        }

        return output;
    }

    private static byte[] Header(FileDiff file, bool whole, bool reverse)
    {
        using var header = new MemoryStream();
        if (whole)
        {
            foreach (var line in file.HeaderLines)
            {
                header.Write(line);
                header.WriteByte((byte)'\n');
            }

            return header.ToArray();
        }

        // The path that exists on the patched side: the index (forward) or the new side (reverse).
        var path = (reverse ? file.NewPathBytes ?? file.OldPathBytes : file.OldPathBytes ?? file.NewPathBytes) ?? [];
        var a = PathQuoting.Quoted(path, "a/");
        var b = PathQuoting.Quoted(path, "b/");
        // As git does, a name with a space (quoted or not) gets a TAB after it on the `---`/`+++` lines.
        var tab = path.Contains((byte)' ') ? "\t"u8 : ""u8;
        header.Write("diff --git "u8);
        header.Write(a);
        header.WriteByte((byte)' ');
        header.Write(b);
        header.Write("\n--- "u8);
        header.Write(a);
        header.Write(tab);
        header.Write("\n+++ "u8);
        header.Write(b);
        header.Write(tab);
        header.WriteByte((byte)'\n');
        return header.ToArray();
    }
}
