// Stash and resolve entries of the undo journal. A stash save, drop, apply or pop is its own entry: the stash (commit
// and message) and, for every path it touched, the stage-0 index entry and the worktree file before and after it (as
// blobs). Undo and redo move those paths one by one and store or drop the stash; `before`/`after` are HEAD-less
// placeholders the step never reads. A resolve entry (a conflicted file resolved while an operation is stopped) lives in
// its own lists, tied to that operation, and steps only while that operation is still at the same stop.
//
// The Rust core records and steps both kinds; here are their shapes, which reading and validating the file needs.
//
// Ported from UndoJournal.swift at 52c12c9. Windows addition: every recorded path follows the Windows rules on every
// host (RepoPath.IsSafe).
using System.Text.Json.Serialization;

namespace Histq.Core;

public sealed partial class UndoJournal
{
    /// <summary>The stash a stash entry saved or dropped: its commit and its reflog message (<c>stash store -m</c> puts
    /// both back).</summary>
    internal sealed record StashRef(
        [property: JsonPropertyName("hash")] string Hash,
        [property: JsonPropertyName("message")] string Message);

    /// <summary>One path's stage-0 index entry and worktree file; null when absent.</summary>
    internal sealed record PathState(
        [property: JsonPropertyName("index")] PathState.IndexEntry? Index = null,
        [property: JsonPropertyName("file")] PathState.FileState? File = null)
    {
        /// <summary>The index modes recorded: a gitlink (submodule) is left out.</summary>
        internal static readonly IReadOnlySet<string> Modes = new HashSet<string>(StringComparer.Ordinal)
        {
            "100644", "100755", "120000",
        };

        internal sealed record IndexEntry(
            [property: JsonPropertyName("mode")] string Mode,
            [property: JsonPropertyName("blob")] string Blob);

        /// <summary>The file's bytes as a blob (<c>hash-object -w --no-filters</c>; a symlink's target).
        /// <paramref name="Directory"/>: a Windows symlink to a folder, as <see cref="UntrackedFile"/> records it (left
        /// out otherwise, so the Mac's shape is kept).</summary>
        internal sealed record FileState(
            [property: JsonPropertyName("blob")] string Blob,
            [property: JsonPropertyName("kind")] FileKind Kind,
            [property: JsonPropertyName("directory")] bool? Directory = null);
    }

    /// <summary>A path a stash save, apply or pop touched (top-level relative), before and after it.</summary>
    internal sealed record StashedPath(
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("before")] PathState Before,
        [property: JsonPropertyName("after")] PathState After);

    /// <summary>A stopped merge, rebase, cherry-pick, revert or <c>git am</c>, told apart from its next stop or the next
    /// run of the same kind: <paramref name="Operation"/> (<see cref="RepoState.Describe"/>), the commit it stopped at
    /// (<c>MERGE_HEAD</c>, <c>REBASE_HEAD</c>, <c>CHERRY_PICK_HEAD</c> or <c>REVERT_HEAD</c>, the first that exists; for
    /// <c>git am</c> the number of the patch, <c>rebase-apply/next</c>) and HEAD.</summary>
    internal sealed record OperationKey(
        [property: JsonPropertyName("operation")] string Operation,
        [property: JsonPropertyName("stop")] string? Stop = null,
        [property: JsonPropertyName("head")] string? Head = null);

    /// <summary>The files resolved during <paramref name="Operation"/> (kind <see cref="Kind.Resolve"/>, one path each:
    /// <c>after</c> the resolved state). Their own lists: they never touch <c>pending</c> or the main lists, and they are
    /// forgotten once the operation moved on.</summary>
    internal sealed record Resolves(
        [property: JsonPropertyName("operation")] OperationKey Operation,
        [property: JsonPropertyName("undo")] List<Entry> Undo,
        [property: JsonPropertyName("redo")] List<Entry> Redo);

    public sealed partial class Entry
    {
        /// <summary>Stash kinds only (left out otherwise, so the other kinds keep their shape). A step uses these and
        /// not <see cref="Before"/>/<see cref="After"/>.</summary>
        [JsonInclude, JsonPropertyName("stash"), JsonPropertyOrder(1)]
        internal StashRef? Stash { get; }

        /// <summary>The paths a stash save, apply or pop (or a resolve) touched.</summary>
        [JsonInclude, JsonPropertyName("paths"), JsonPropertyOrder(1)]
        internal IReadOnlyList<StashedPath>? Paths { get; }

        /// <summary>A stash pop: whether it dropped the stash (undo stores it back, redo drops it again).</summary>
        [JsonInclude, JsonPropertyName("dropped"), JsonPropertyOrder(1)]
        internal bool? Dropped { get; }
    }

    public sealed partial class State
    {
        /// <summary>Left out when there are none, so older journal files still decode.</summary>
        [JsonInclude, JsonPropertyName("resolves"), JsonPropertyOrder(1)]
        internal Resolves? Resolves { get; set; }

        /// <summary>What Undo would step while an operation is in progress (<see cref="LoadAsync"/> leaves out another
        /// operation's).</summary>
        [JsonIgnore]
        public Entry? NextResolveUndo => Resolves is { Undo.Count: > 0 } resolves ? resolves.Undo[^1] : null;

        [JsonIgnore]
        public Entry? NextResolveRedo => Resolves is { Redo.Count: > 0 } resolves ? resolves.Redo[^1] : null;
    }

    // Validation of the untrusted file.

    /// <summary>The stash part of <see cref="Validate"/>: a full-length stash id (the null id of
    /// <c>update-index</c> is built from it) and a one-line message; every recorded path's index mode one of
    /// <see cref="PathState.Modes"/>, its blobs full object ids, and the path itself safe by the Windows rules (no NUL,
    /// which would end it early in <c>update-index -z</c> input), each path once.</summary>
    private static void ValidateStash(Entry entry)
    {
        if (entry.Stash is { } stash
            && (stash.Hash is null || stash.Message is null || !IsFullObjectID(stash.Hash)
                || stash.Message.Any(c => c is '\n' or '\v' or '\f' or '\r' or '\0' or '\u0085' or '\u2028' or '\u2029')))
        {
            throw new UndoError(UndoErrorKind.UnreadableJournal);
        }

        if (entry.Paths is not { } paths)
        {
            return;
        }

        if (paths.Count > MaxContentPaths || paths.Any(path => path?.Path is null || path.Before is null || path.After is null)
            || paths.Select(path => path.Path).Distinct(StringComparer.Ordinal).Count() != paths.Count)
        {
            throw new UndoError(UndoErrorKind.UnreadableJournal);
        }

        foreach (var path in paths)
        {
            foreach (var state in new[] { path.Before, path.After })
            {
                if ((state.Index is { } index
                     && (index.Mode is null || index.Blob is null || !PathState.Modes.Contains(index.Mode)
                         || !IsFullObjectID(index.Blob)))
                    || (state.File is { } file && (file.Blob is null || !IsFullObjectID(file.Blob))))
                {
                    throw new UndoError(UndoErrorKind.UnreadableJournal);
                }
            }

            if (!RepoPath.IsSafe(path.Path, PathFlavor.Windows))
            {
                throw UndoError.UnsafePath(path.Path);
            }
        }
    }
}
