// Stash and resolve entries of the undo journal. A stash save, drop, apply or pop is its own entry: the stash (commit
// and message) and, for every path it touched, the stage-0 index entry and the worktree file before and after it (as
// blobs). Undo and redo move those paths one by one and store or drop the stash; `before`/`after` are HEAD-less
// placeholders the step never reads. A resolve entry (a conflicted file resolved while an operation is stopped) lives in
// its own lists, tied to that operation, and steps only while that operation is still at the same stop.
//
// The Rust core records the stash entries and steps both kinds; recording a resolve is still here, with the shapes of
// both, which reading and validating the file needs.
//
// Ported from UndoJournal.swift at 52c12c9. Windows additions: every recorded path follows the Windows rules on every
// host (RepoPath.IsSafe), and a path below a link is never read (left out).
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

    // Recording resolves (inside the operation's write lane; GitOperations.ResolveAsync).

    /// <summary>A conflicted path about to be resolved (top-level relative) and the operation it belongs to.</summary>
    internal sealed record ResolveStart(OperationKey Key, string Path);

    /// <summary>
    /// The operation in progress and the conflicted <paramref name="path"/> (relative to <c>cwdOps.Cwd</c>) from the
    /// top level, right before it is resolved. Null when it cannot be undone: no operation (a conflicting stash pop), a
    /// path the Windows rules refuse, or a path that is not unmerged with both sides (<c>checkout -m</c> cannot rebuild a
    /// conflict where one side deleted the file).
    /// </summary>
    internal async Task<ResolveStart?> BeginResolveAsync(string path, GitOperations cwdOps)
    {
        try
        {
            var (ops, prefix) = await TopLevelAsync(cwdOps).ConfigureAwait(false);
            var full = prefix + path;
            if (await OperationKeyAsync(ops).ConfigureAwait(false) is not { } key
                || !RepoPath.IsSafe(full, PathFlavor.Windows))
            {
                return null;
            }

            var unmerged = (await ops.ExecAsync(["--literal-pathspecs", "ls-files", "-u", "-z", "--", full])
                .ConfigureAwait(false)).Text;
            // `<mode> <blob> <stage>\t<path>` records.
            var stages = unmerged.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(record => record.Split('\t', 2)[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault())
                .ToHashSet(StringComparer.Ordinal);
            return stages.Contains("2") && stages.Contains("3") ? new ResolveStart(key, full) : null;
        }
        catch (Exception error) when (IsExpected(error))
        {
            return null;
        }
    }

    /// <summary>Records the resolved state of the path <see cref="BeginResolveAsync"/> returned (its blobs stored) as a
    /// resolve entry of that operation, never through <see cref="Append"/>: <c>pending</c> and the main lists stay as
    /// they are. Never throws.</summary>
    internal async Task FinishResolveAsync(ResolveStart start, string title, GitOperations cwdOps)
    {
        try
        {
            var ops = (await TopLevelAsync(cwdOps).ConfigureAwait(false)).Ops;
            var states = await PathStatesAsync([start.Path], ops).ConfigureAwait(false);
            if (!states.TryGetValue(start.Path, out var resolved))
            {
                return;
            }

            var unused = new Snapshot(new Head(), [], new string('0', 40));
            var entry = new Entry(
                Guid.NewGuid(), Kind.Resolve, title, DateTimeOffset.UtcNow, Mode.Index, unused, unused,
                paths: [new StashedPath(start.Path, new PathState(), resolved)]);
            Validate(entry);
            if (SwiftJson.Serialize(entry, SwiftJsonFormatting.None, SwiftJson.Iso8601Options).Length > MaxEntrySize)
            {
                return;
            }

            var state = LoadOrEmpty();
            var resolves = state.Resolves is { } current && current.Operation == start.Key
                ? current
                : new Resolves(start.Key, [], []);
            resolves.Undo.Add(entry);
            if (resolves.Undo.Count > Limit)
            {
                resolves.Undo.RemoveRange(0, resolves.Undo.Count - Limit);
            }

            resolves.Redo.Clear();
            state.Resolves = resolves;
            Save(state);
        }
        catch (Exception error) when (IsExpected(error))
        {
        }
    }

    // Reading the paths.

    /// <summary>
    /// The state of each of <paramref name="paths"/> (top-level relative; the files are stored as blobs). A path left
    /// out cannot be recorded: a conflict, a submodule or another mode, a folder, one the Windows rules refuse, one
    /// below a link (never read: git would read through it), or one that cannot be read.
    /// </summary>
    internal static async Task<Dictionary<string, PathState>> PathStatesAsync(
        IReadOnlyList<string> paths, GitOperations ops)
    {
        var index = new Dictionary<string, PathState.IndexEntry>(StringComparer.Ordinal);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        // `<mode> <blob> <stage>\t<path>`, matched by exact path (a pathspec `a` would also match `a/b`).
        var listed = (await ops.ExecAsync(["ls-files", "--stage", "-z"]).ConfigureAwait(false)).Text;
        foreach (var record in listed.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = record.Split('\t', 2);
            var fields = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || fields.Length != 3)
            {
                continue;
            }

            if (fields[2] == "0" && PathState.Modes.Contains(fields[0]))
            {
                index[parts[1]] = new PathState.IndexEntry(fields[0], fields[1]);
            }
            else
            {
                skipped.Add(parts[1]);
            }
        }

        var states = new Dictionary<string, PathState>(StringComparer.Ordinal);
        var files = new List<(string Path, FileKind Kind, bool Directory)>();
        foreach (var path in paths)
        {
            if (skipped.Contains(path) || !RepoPath.IsSafe(path, PathFlavor.Windows))
            {
                continue;
            }

            string full;
            try
            {
                full = RepoPath.CheckedFolders(ops.Cwd, path, create: false);
            }
            catch (UndoError)
            {
                continue;
            }

            switch (RepoPath.Lstat(full))
            {
                case RepoPath.EntryKind.Missing:
                    states[path] = new PathState(index.GetValueOrDefault(path));
                    break;
                case RepoPath.EntryKind.Link or RepoPath.EntryKind.File when FileKindOf(ops.Cwd, path) is { } kind:
                    files.Add((path, kind, kind == FileKind.Symlink && IsDirectoryLink(full)));
                    break;
            }
        }

        var blobs = await HashesAsync(files.Select(file => (file.Path, file.Kind)).ToList(), ops).ConfigureAwait(false);
        for (var i = 0; i < files.Count; i++)
        {
            var (path, kind, directory) = files[i];
            states[path] = new PathState(
                index.GetValueOrDefault(path), new PathState.FileState(blobs[i], kind, directory ? true : null));
        }

        return states;
    }

    // The operation in progress.

    /// <summary>The operation in progress (<see cref="OperationKey"/>); null when there is none. Throws
    /// <see cref="GitError"/> when git cannot tell.</summary>
    internal static async Task<OperationKey?> OperationKeyAsync(GitOperations ops)
    {
        var operation = await RepoState.ReadOperationAsync(ops.Runner, ops.Cwd, ops.Env).ConfigureAwait(false);
        if (operation == RepoState.Operation.None)
        {
            return null;
        }

        async Task<string?> OidAsync(string name) =>
            Trimmed((await ops.ExecAsync(["rev-parse", "-q", "--verify", name], allowedExitCodes: [0, 1])
                .ConfigureAwait(false)).Text);

        string? stop = null;
        foreach (var name in new[] { "MERGE_HEAD", "REBASE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD" })
        {
            stop = await OidAsync(name).ConfigureAwait(false);
            if (stop is not null)
            {
                break;
            }
        }

        // `git am` writes none of them, and a skip into the next conflict keeps HEAD: the patch number tells the stops
        // apart.
        if (operation == RepoState.Operation.Am)
        {
            var printed = Trimmed((await ops.ExecAsync(
                ["rev-parse", "--path-format=absolute", "--git-path", "rebase-apply/next"]).ConfigureAwait(false)).Text);
            stop = printed is not null && GitOperations.LocalPath(printed, ops.Cwd) is { } next ? ReadTrimmed(next) : null;
        }

        return new OperationKey(RepoState.Describe(operation), stop, await OidAsync("HEAD").ConfigureAwait(false));
    }

    private static string? ReadTrimmed(string path)
    {
        try
        {
            return Trimmed(System.IO.File.ReadAllText(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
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
