// Stash and resolve entries of the undo journal. A stash save, drop, apply or pop is its own entry: the stash (commit
// and message) and, for every path it touched, the stage-0 index entry and the worktree file before and after it (as
// blobs). Undo and redo move those paths one by one and store or drop the stash; `before`/`after` are HEAD-less
// placeholders the step never reads. A resolve entry (a conflicted file resolved while an operation is stopped) lives in
// its own lists, tied to that operation, and steps only while that operation is still at the same stop.
//
// Ported from UndoJournal.swift at 52c12c9: StashRef, PathState, StashedPath, Entry's stash fields, OperationKey,
// Resolves and State.resolves (111-277); beginStashSave, finishStashSave, beginStashApply, finishStashApply,
// recordStash, beginResolve, finishResolve (417-550); step's resolve branch (555-566) and stashes (577-580); stepStash
// (630-678); load(ops)'s resolves filter (733-747); operationKey (773-793); changedPaths, statusRecords, pathStates,
// stashTouched (916-1004); requireObjects(commit:blobs:) (1078-1085); the stash part of validate() (1234-1251). Ported
// from UndoJournal.swift at d4011a0: stepResolve (680-727) and fileState (978-990). Windows additions: every recorded
// path follows the Windows rules on every host (RepoPath.IsSafe); a path below a link is never read or written (left
// out when recording, refused when stepping, as the discard does); before a step writes a file it checks the stash's
// own listing (`stash^1 stash` plus its `^3` untracked files), or for a resolve the index's listing of its path, for
// links; and a recorded symlink goes through the same target and rights checks as a discard's.
using System.Globalization;
using System.Text;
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
        /// <summary>Stash kinds only (left out otherwise, so the other kinds keep their shape). Their step uses these
        /// and not <see cref="Before"/>/<see cref="After"/>.</summary>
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

    // Recording stashes (inside the operation's write lane).

    /// <summary>What a stash save starts from: every path <c>status</c> lists with its state, the stash list and the
    /// operation in progress.</summary>
    internal sealed record StashStart(
        IReadOnlyDictionary<string, PathState> States, IReadOnlyList<string> Stashes, RepoState.Operation Operation);

    /// <summary>What a stash apply or pop starts from: the stash, the paths it touches with their state, and the
    /// status.</summary>
    internal sealed record StashApplyStart(
        StashRef Stash, IReadOnlyDictionary<string, PathState> Paths, IReadOnlyDictionary<string, string> Status);

    /// <summary>A conflicted path about to be resolved (top-level relative) and the operation it belongs to.</summary>
    internal sealed record ResolveStart(OperationKey Key, string Path);

    /// <summary>
    /// Takes the state of every path <c>status</c> lists right before a <c>stash push</c> (the paths it touches are only
    /// known after it; a superset). Null when it cannot be taken (or there are more than
    /// <see cref="MaxContentPaths"/>): the push still runs, not undoable.
    /// </summary>
    internal async Task<StashStart?> BeginStashSaveAsync(GitOperations cwdOps)
    {
        try
        {
            var ops = (await TopLevelAsync(cwdOps).ConfigureAwait(false)).Ops;
            var operation = await RepoState.ReadOperationAsync(ops.Runner, ops.Cwd, ops.Env).ConfigureAwait(false);
            var stashes = await StashListAsync(ops).ConfigureAwait(false);
            var changed = await ChangedPathsAsync(ops).ConfigureAwait(false);
            if (changed.Count > MaxContentPaths)
            {
                return null;
            }

            var states = await PathStatesAsync(changed, write: true, ops).ConfigureAwait(false);
            return new StashStart(states, stashes.Select(stash => stash.Hash).ToList(), operation);
        }
        catch (Exception error) when (IsExpected(error))
        {
            return null;
        }
    }

    /// <summary>
    /// Records the stash a <c>stash push</c> saved, with the before- and after-state of every path it touched. Records
    /// nothing unless exactly one new stash is on top (an empty push adds none; one that ended a stopped pull's merge
    /// adds git's auto-stash above it), the operation in progress is the same, and every touched path was recorded
    /// before (a folder, a submodule, a conflict or a path below a link never is). Never throws.
    /// </summary>
    internal async Task FinishStashSaveAsync(StashStart start, GitOperations cwdOps)
    {
        try
        {
            var ops = (await TopLevelAsync(cwdOps).ConfigureAwait(false)).Ops;
            var stashes = await StashListAsync(ops).ConfigureAwait(false);
            if (stashes.Count == 0 || !stashes.Skip(1).Select(stash => stash.Hash).SequenceEqual(start.Stashes)
                || await RepoState.ReadOperationAsync(ops.Runner, ops.Cwd, ops.Env).ConfigureAwait(false) != start.Operation)
            {
                return;
            }

            var stash = stashes[0];
            var touched = await StashTouchedAsync(stash.Hash, index: true, ops).ConfigureAwait(false);
            if (touched.Count == 0 || touched.Count > MaxContentPaths)
            {
                return;
            }

            var after = await PathStatesAsync(touched, write: true, ops).ConfigureAwait(false);
            var paths = new List<StashedPath>();
            foreach (var path in touched.Order(StringComparer.Ordinal))
            {
                if (!start.States.TryGetValue(path, out var old) || !after.TryGetValue(path, out var now))
                {
                    return;
                }

                paths.Add(new StashedPath(path, old, now));
            }

            RecordStash(Kind.StashSave, "Stash changes", new StashRef(stash.Hash, stash.Message), paths);
        }
        catch (Exception error) when (IsExpected(error))
        {
        }
    }

    /// <summary>
    /// Takes the state of every path the stash <paramref name="hash"/> touches (its working tree against its base, and
    /// its untracked files; never <c>stash show</c>, which follows <c>diff.renames</c> and
    /// <c>stash.showIncludeUntracked</c>) and the status, right before a <c>stash apply</c> or <c>pop</c>. Null when one
    /// of them cannot be recorded (a conflict, a submodule, a folder, a path below a link): the apply still runs, not
    /// undoable.
    /// </summary>
    internal async Task<StashApplyStart?> BeginStashApplyAsync(string hash, GitOperations cwdOps)
    {
        try
        {
            var ops = (await TopLevelAsync(cwdOps).ConfigureAwait(false)).Ops;
            var stash = (await StashListAsync(ops).ConfigureAwait(false)).FirstOrDefault(listed => listed.Hash == hash);
            if (stash.Hash is null)
            {
                return null;
            }

            var touched = await StashTouchedAsync(hash, index: false, ops).ConfigureAwait(false);
            if (touched.Count == 0 || touched.Count > MaxContentPaths)
            {
                return null;
            }

            var paths = await PathStatesAsync(touched, write: true, ops).ConfigureAwait(false);
            if (paths.Count != touched.Count)
            {
                return null;
            }

            var status = await StatusRecordsAsync(ops).ConfigureAwait(false);
            return new StashApplyStart(new StashRef(stash.Hash, stash.Message), paths, status);
        }
        catch (Exception error) when (IsExpected(error))
        {
            return null;
        }
    }

    /// <summary>
    /// Records a clean <c>stash apply</c> or <c>pop</c> with the before- and after-state of every path it touched;
    /// returns whether it did. Records nothing when the index has conflicts or a path outside the recorded ones changed
    /// (merge-ort follows renames: the stash's edit of <c>a.txt</c> can land in <c>b.txt</c>), so undo never misses a
    /// change. Never throws.
    /// </summary>
    internal async Task<bool> FinishStashApplyAsync(StashApplyStart start, bool pop, GitOperations cwdOps)
    {
        try
        {
            var ops = (await TopLevelAsync(cwdOps).ConfigureAwait(false)).Ops;
            var status = await StatusRecordsAsync(ops).ConfigureAwait(false);
            if (status.Values.Any(record => record.StartsWith("u ", StringComparison.Ordinal))
                || !start.Status.Keys.Union(status.Keys).All(path =>
                    start.Paths.ContainsKey(path)
                    || start.Status.GetValueOrDefault(path) == status.GetValueOrDefault(path)))
            {
                return false;
            }

            var after = await PathStatesAsync(start.Paths.Keys.ToList(), write: true, ops).ConfigureAwait(false);
            var stashes = await StashListAsync(ops).ConfigureAwait(false);
            var paths = new List<StashedPath>();
            foreach (var (path, old) in start.Paths.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!after.TryGetValue(path, out var now))
                {
                    return false;
                }

                paths.Add(new StashedPath(path, old, now));
            }

            return RecordStash(
                pop ? Kind.StashPop : Kind.StashApply, pop ? "Pop stash" : "Apply stash", start.Stash, paths,
                pop ? stashes.All(stash => stash.Hash != start.Stash.Hash) : null);
        }
        catch (Exception error) when (IsExpected(error))
        {
            return false;
        }
    }

    /// <summary>
    /// Records a stash save, drop, apply or pop as its own entry: <c>refs/stash</c> is in no snapshot, so
    /// <see cref="FinishAsync"/>'s "changed nothing" guard does not apply, and the pending operation stays (a stash can
    /// be saved, dropped or applied while a merge is stopped). Its step never reads <c>before</c>/<c>after</c>: both are
    /// HEAD-less, with the stash commit as <c>index</c>. An entry <see cref="Validate"/> would refuse, or one larger
    /// than <see cref="MaxEntrySize"/>, is not recorded. Returns whether the journal was written; never throws.
    /// </summary>
    internal bool RecordStash(
        Kind kind, string title, StashRef stash, IReadOnlyList<StashedPath>? paths, bool? dropped = null)
    {
        try
        {
            var unused = new Snapshot(new Head(), [], stash.Hash);
            var entry = new Entry(
                Guid.NewGuid(), kind, title, DateTimeOffset.UtcNow, Mode.Index, unused, unused, null, stash, paths,
                dropped);
            Validate(entry);
            var state = LoadOrEmpty();
            if (!Append(entry, state, keepingPending: true))
            {
                return false;
            }

            Save(state, entry);
            return true;
        }
        catch (Exception error) when (IsExpected(error))
        {
            return false;
        }
    }

    // Recording resolves (inside the operation's write lane; GitOperations.ResolveAsync).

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
            var states = await PathStatesAsync([start.Path], write: true, ops).ConfigureAwait(false);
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

    // Undo and redo (inside the write lane).

    /// <summary>
    /// Undo and redo of a resolved file (<paramref name="ops"/> at the worktree's top level), moving the entry between
    /// the lists of <paramref name="resolves"/>. Checks everything first, so a refusal changes nothing: the path is not
    /// below a link, by name and in the index's listing (<see cref="UndoErrorKind.UnsafePath"/>). Undo runs only while
    /// the index entry and the file are still the resolved ones, and puts the conflict back from git's resolve-undo
    /// record (<c>checkout -m</c>: the three stages and the markers; <c>git add</c> writes the record, the commit ends
    /// it), refusing with <see cref="UndoErrorKind.ConflictGone"/> when git has none or cannot use it. Redo runs only
    /// while the path is still unmerged and the file is the one undo left (so no edit is overwritten), then writes the
    /// resolved file back and stages it.
    /// </summary>
    private static async Task<Entry> StepResolveAsync(Direction direction, Resolves resolves, GitOperations ops)
    {
        var list = direction == Direction.Undo ? resolves.Undo : resolves.Redo;
        if (list.Count == 0)
        {
            throw new UndoError(direction == Direction.Undo ? UndoErrorKind.NothingToUndo : UndoErrorKind.NothingToRedo);
        }

        var entry = list[^1];
        Validate(entry);
        if (entry.Kind != Kind.Resolve || entry.Paths is not [var path])
        {
            throw new UndoError(UndoErrorKind.UnreadableJournal);
        }

        // Before git or a hash reads the file: a folder swapped for a junction since is refused.
        RequirePathsInside([path], ops.Cwd);
        try
        {
            await ops.RequireWritesInsideAsync(["--literal-pathspecs", "ls-files", "-z", "--full-name", "--", path.Path])
                .ConfigureAwait(false);
        }
        catch (GitOperationError error)
            when (error.Kind is GitOperationErrorKind.PathInsideLink or GitOperationErrorKind.UnreadablePath)
        {
            throw UndoError.UnsafePath(error.Value);
        }

        async Task<bool> UnmergedAsync() =>
            (await ops.ExecAsync(["--literal-pathspecs", "ls-files", "-u", "-z", "--", path.Path]).ConfigureAwait(false))
            .Stdout.Length > 0;
        if (direction == Direction.Undo)
        {
            var current = await PathStatesAsync([path.Path], write: false, ops).ConfigureAwait(false);
            if (!current.TryGetValue(path.Path, out var now) || now != path.After)
            {
                throw new UndoError(UndoErrorKind.RepositoryChanged);
            }

            var record = await ops.ExecAsync(["--literal-pathspecs", "ls-files", "--resolve-undo", "-z", "--", path.Path])
                .ConfigureAwait(false);
            if (record.Stdout.Length == 0)
            {
                throw new UndoError(UndoErrorKind.ConflictGone);
            }

            try
            {
                await ops.ExecAsync(["--literal-pathspecs", "checkout", "-m", "--", path.Path]).ConfigureAwait(false);
            }
            catch (GitError)
            {
                throw new UndoError(UndoErrorKind.ConflictGone);
            }

            // An older git may exit 0 without bringing the stages back.
            if (!await UnmergedAsync().ConfigureAwait(false))
            {
                throw new UndoError(UndoErrorKind.ConflictGone);
            }

            var conflicted = new PathState(File: await FileStateAsync(path.Path, ops).ConfigureAwait(false));
            entry = new Entry(entry.Id, entry.Kind, entry.Title, entry.Date, entry.Mode, entry.Before, entry.After,
                paths: [new StashedPath(path.Path, conflicted, path.After)]);
            resolves.Undo.RemoveAt(resolves.Undo.Count - 1);
            resolves.Redo.Add(entry);
            return entry;
        }

        if (!await UnmergedAsync().ConfigureAwait(false)
            || await FileStateAsync(path.Path, ops).ConfigureAwait(false) != path.Before.File)
        {
            throw new UndoError(UndoErrorKind.RepositoryChanged);
        }

        var blobs = new[] { path.After.Index?.Blob, path.After.File?.Blob }.OfType<string>().ToList();
        if (blobs.Count > 0)
        {
            var input = Encoding.UTF8.GetBytes(string.Concat(blobs.Select(blob => blob + "\n")));
            var output = (await ops.ExecAsync(["cat-file", "--batch-check"], input).ConfigureAwait(false)).Text;
            if (output.Split('\n').Any(line => line.EndsWith(" missing", StringComparison.Ordinal)))
            {
                throw new UndoError(UndoErrorKind.ObjectsMissing);
            }
        }

        if (path.After.File is { } resolved)
        {
            await CheckSymlinksAsync([AsUntracked(path.Path, resolved)], ops).ConfigureAwait(false);
        }

        var full = RepoPath.CheckedFolders(ops.Cwd, path.Path, create: path.After.File is not null);
        RemoveLeaf(full);
        if (path.After.File is { } file)
        {
            await WriteFileAsync(AsUntracked(path.Path, file), full, ops).ConfigureAwait(false);
        }

        await ops.ExecAsync(["--literal-pathspecs", "add", "-A", "--", path.Path]).ConfigureAwait(false);
        resolves.Redo.RemoveAt(resolves.Redo.Count - 1);
        resolves.Undo.Add(entry);
        return entry;
    }

    /// <summary>The worktree file at <paramref name="path"/> (top-level relative) as <see cref="PathStatesAsync"/>
    /// records it, its blob not stored; null when absent (or a folder). Also for an unmerged path, which
    /// <see cref="PathStatesAsync"/> leaves out.</summary>
    private static async Task<PathState.FileState?> FileStateAsync(string path, GitOperations ops)
    {
        if (FileKindOf(ops.Cwd, path) is not { } kind)
        {
            return null;
        }

        var directory = kind == FileKind.Symlink && IsDirectoryLink(RepoPath.CheckedFolders(ops.Cwd, path, create: false));
        var blobs = await HashesAsync([(path, kind)], write: false, ops).ConfigureAwait(false);
        return new PathState.FileState(blobs[0], kind, directory ? true : null);
    }

    /// <summary>
    /// Undo and redo of a stash save, drop, apply or pop (<paramref name="ops"/> at the worktree's top level). Checks
    /// everything first, so a refusal changes nothing: no recorded path lies below a link, the stash is listed when this
    /// step drops it and not listed when it stores it back (<c>stash store</c> would list it twice), every touched path is
    /// in the state this step starts from, git still has the stash commit and every recorded blob, the files it writes
    /// pass the stash's listing (<see cref="CheckWritesInsideAsync"/>), and every symlink it writes has a plain target
    /// Windows lets it create. The stash is stored back before the files lose the content it holds, and dropped only
    /// once they have it back; an apply (or a pop that kept its stash) leaves the list alone. Paths go back one by one
    /// (index and file), never with <c>stash apply --index</c>: a partial stash holds the whole index, which conflicts
    /// when another file is staged; and only the recorded paths move.
    /// </summary>
    private static async Task StepStashAsync(Direction direction, Entry entry, GitOperations ops)
    {
        if (entry.Stash is not { } stash || (entry.Kind != Kind.StashDrop && entry.Paths is not { Count: > 0 }))
        {
            throw new UndoError(UndoErrorKind.UnreadableJournal);
        }

        var paths = entry.Paths ?? [];
        // Before git or a hash reads a file: a folder swapped for a junction since is refused by name.
        RequirePathsInside(paths, ops.Cwd);
        // Undo of a drop or of a pop that dropped, and redo of a save, put the stash back; their opposites remove it.
        var moves = entry.Kind != Kind.StashApply && (entry.Kind != Kind.StashPop || entry.Dropped == true);
        var stores = moves && (entry.Kind == Kind.StashSave) == (direction == Direction.Redo);
        var position = (await StashListAsync(ops).ConfigureAwait(false)).FindIndex(listed => listed.Hash == stash.Hash);
        if (moves && (position < 0) != stores)
        {
            throw new UndoError(UndoErrorKind.RepositoryChanged);
        }

        var current = await PathStatesAsync(paths.Select(path => path.Path).ToList(), write: false, ops)
            .ConfigureAwait(false);
        if (!paths.All(path => current.TryGetValue(path.Path, out var now)
                && now == (direction == Direction.Undo ? path.After : path.Before)))
        {
            throw new UndoError(UndoErrorKind.RepositoryChanged);
        }

        var blobs = paths.SelectMany(path => new[] { path.Before, path.After })
            .SelectMany(state => new[] { state.Index?.Blob, state.File?.Blob }).OfType<string>().ToList();
        await RequireStashObjectsAsync(stash.Hash, blobs, ops).ConfigureAwait(false);
        var targets = paths
            .Select(path => (path.Path, State: direction == Direction.Undo ? path.Before : path.After))
            .Where(target => current[target.Path] != target.State).ToList();
        if (targets.Count > 0)
        {
            // The listings read the stash commit, checked above.
            await CheckWritesInsideAsync(entry, direction, entry.After, entry.Before, ops).ConfigureAwait(false);
            await CheckSymlinksAsync(
                targets.Where(target => target.State.File is not null)
                    .Select(target => AsUntracked(target.Path, target.State.File!)),
                ops).ConfigureAwait(false);
        }

        if (stores)
        {
            await ops.ExecAsync(["stash", "store", $"--message={stash.Message}", stash.Hash]).ConfigureAwait(false);
        }

        if (targets.Count > 0)
        {
            // Mode 0 removes an entry; its object id only needs the repository's length (Validate checks it).
            var none = new string('0', stash.Hash.Length);
            var info = string.Concat(targets.Select(target =>
                $"{target.State.Index?.Mode ?? "0"} {target.State.Index?.Blob ?? none}\t{target.Path}\0"));
            await ops.ExecAsync(["update-index", "-z", "--index-info"], Encoding.UTF8.GetBytes(info))
                .ConfigureAwait(false);
            foreach (var target in targets)
            {
                var full = RepoPath.CheckedFolders(ops.Cwd, target.Path, create: target.State.File is not null);
                RemoveLeaf(full);
                if (target.State.File is { } file)
                {
                    await WriteFileAsync(AsUntracked(target.Path, file), full, ops).ConfigureAwait(false);
                }
            }
        }

        if (moves && position >= 0 && !stores)
        {
            await ops.ExecAsync(
                ["stash", "drop", "--end-of-options", string.Create(CultureInfo.InvariantCulture, $"stash@{{{position}}}")])
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The stash part of <see cref="CheckWritesInsideAsync"/> (<paramref name="root"/> at the top level): no recorded
    /// path lies below a link, and neither does any file the stash holds, listed as <c>stash^1 stash</c> plus the
    /// <c>^3</c> untracked files (<see cref="GitOperationErrorKind.PathInsideLink"/>, mapped by the caller).
    /// </summary>
    private static async Task CheckStashWritesInsideAsync(Entry entry, GitOperations root)
    {
        var stash = entry.Stash ?? throw new UndoError(UndoErrorKind.UnreadableJournal);
        RequirePathsInside(entry.Paths ?? [], root.Cwd);
        await root.RequireWritesInsideAsync([.. TreeDiff, $"{stash.Hash}^1", stash.Hash]).ConfigureAwait(false);
        if (await HasUntrackedAsync(stash.Hash, root).ConfigureAwait(false))
        {
            await root.RequireWritesInsideAsync([.. UntrackedTree, $"{stash.Hash}^3"]).ConfigureAwait(false);
        }
    }

    /// <summary><see cref="UndoErrorKind.UnsafePath"/> for the first of <paramref name="paths"/> below a link
    /// (<see cref="RepoPath.IsBelowLink"/>); each folder is read once.</summary>
    private static void RequirePathsInside(IReadOnlyList<StashedPath> paths, string cwd)
    {
        var folders = new Dictionary<string, RepoPath.EntryKind>(PathFlavor.Host.KeyComparer);
        if (paths.FirstOrDefault(path => RepoPath.IsBelowLink(cwd, path.Path, folders)) is { } linked)
        {
            throw UndoError.UnsafePath(linked.Path);
        }
    }

    /// <summary>Removes what is at <paramref name="full"/> unless it is a folder: a file, or a link as the link itself
    /// (never what it points at).</summary>
    private static void RemoveLeaf(string full)
    {
        switch (RepoPath.Lstat(full))
        {
            case RepoPath.EntryKind.Link when IsDirectoryLink(full):
                Directory.Delete(full);
                break;
            case RepoPath.EntryKind.Link or RepoPath.EntryKind.File:
                System.IO.File.Delete(full);
                break;
        }
    }

    /// <summary>A stash save, drop, apply or pop: stepped by <see cref="StepStashAsync"/>.</summary>
    private static bool IsStashKind(Kind kind) => kind is Kind.StashSave or Kind.StashDrop or Kind.StashApply or Kind.StashPop;

    private static UntrackedFile AsUntracked(string path, PathState.FileState file) =>
        new(path, file.Blob, file.Kind, file.Directory);

    /// <summary>Refuses when <c>git gc</c> pruned the stash <paramref name="commit"/> or one of
    /// <paramref name="blobs"/>, or when the journal names another type.</summary>
    private static async Task RequireStashObjectsAsync(string commit, IReadOnlyList<string> blobs, GitOperations ops)
    {
        var input = string.Concat(blobs.Prepend(commit).Select(oid => oid + "\n"));
        var output = (await ops.ExecAsync(["cat-file", "--batch-check=%(objecttype)"], Encoding.UTF8.GetBytes(input))
            .ConfigureAwait(false)).Text;
        var types = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (types.Any(type => type.EndsWith(" missing", StringComparison.Ordinal)))
        {
            throw new UndoError(UndoErrorKind.ObjectsMissing);
        }

        if (!types.SequenceEqual(blobs.Select(_ => "blob").Prepend("commit")))
        {
            throw new UndoError(UndoErrorKind.UnreadableJournal);
        }
    }

    // Reading the stash and the paths.

    /// <summary>A diff of two trees by path, top-level relative (renames as their two paths).</summary>
    private static readonly string[] TreeDiff = ["diff-tree", "-r", "--name-only", "-z", "--no-renames", "--no-relative"];

    /// <summary>Every file of a tree, from the top level whatever the folder.</summary>
    private static readonly string[] UntrackedTree = ["ls-tree", "-r", "--name-only", "-z", "--full-tree"];

    /// <summary>The stashes, <c>stash@{0}</c> first: commit hash and reflog message (what <c>stash store -m</c>
    /// takes). Every line counts, so a position is the <c>stash@{n}</c> git reads. Inside the lane.</summary>
    internal static async Task<List<(string Hash, string Message)>> StashListAsync(GitOperations ops)
    {
        var text = (await ops.ExecAsync(["stash", "list", "--format=%H %gs"]).ConfigureAwait(false)).Text;
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var parts = line.Split(' ', 2);
            return (parts[0], parts.Length > 1 ? parts[1] : "");
        }).ToList();
    }

    /// <summary>
    /// The paths the stash <paramref name="hash"/> touched (top-level relative): its working tree and
    /// (<paramref name="index"/>) index against its base, and its untracked files. A partial stash holds the whole
    /// index, so this can include staged files it left as they were. A path that is not UTF-8 throws
    /// <see cref="GitOperationErrorKind.UnreadablePath"/> (the journal then records nothing).
    /// </summary>
    internal static async Task<List<string>> StashTouchedAsync(string hash, bool index, GitOperations ops)
    {
        // Only a full object id reaches git as a revision.
        if (!IsFullObjectID(hash))
        {
            throw GitError.Other(0, "not a stash commit");
        }

        // Decoded strictly (RepoPath.ListedPaths): the stash apply guard checks these paths for links.
        var lists = new List<List<string>>
        {
            RepoPath.ListedPaths((await ops.ExecAsync([.. TreeDiff, $"{hash}^1", hash]).ConfigureAwait(false)).Stdout),
        };
        if (index)
        {
            lists.Add(RepoPath.ListedPaths(
                (await ops.ExecAsync([.. TreeDiff, $"{hash}^1", $"{hash}^2"]).ConfigureAwait(false)).Stdout));
        }

        if (await HasUntrackedAsync(hash, ops).ConfigureAwait(false))
        {
            lists.Add(RepoPath.ListedPaths(
                (await ops.ExecAsync([.. UntrackedTree, $"{hash}^3"]).ConfigureAwait(false)).Stdout));
        }

        return lists.SelectMany(list => list).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Whether the stash <paramref name="hash"/> (a full object id) holds untracked files (<c>^3</c>).</summary>
    private static async Task<bool> HasUntrackedAsync(string hash, GitOperations ops) =>
        (await ops.ExecAsync(["rev-parse", "-q", "--verify", $"{hash}^3"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false)).ExitCode == 0;

    /// <summary>Every path <c>status</c> lists (staged, unstaged and untracked files, a rename as its two paths),
    /// top-level relative.</summary>
    internal static async Task<List<string>> ChangedPathsAsync(GitOperations ops) =>
        (await StatusRecordsAsync(ops).ConfigureAwait(false)).Keys.Where(path => !path.EndsWith('/')).ToList();

    /// <summary>Every <c>status</c> record by its path (top-level relative; a nested repository as <c>dir/</c>). A
    /// record that is not UTF-8 throws <see cref="GitOperationErrorKind.UnreadablePath"/>.</summary>
    internal static async Task<Dictionary<string, string>> StatusRecordsAsync(GitOperations ops)
    {
        var output = (await ops.ExecAsync(["status", "--porcelain=v2", "-z", "--untracked-files=all", "--no-renames"])
            .ConfigureAwait(false)).Stdout;
        var records = new Dictionary<string, string>(StringComparer.Ordinal);
        // Decoded strictly (RepoPath.ListedPaths; the fields before the path are ASCII): the paths go to the link
        // guards of PathStatesAsync.
        foreach (var record in RepoPath.ListedPaths(output))
        {
            // `1 XY sub mH mI mW hH hI <path>`, `u XY sub m1 m2 m3 mW h1 h2 h3 <path>`, `? <path>`.
            int? fields = record[0] switch
            {
                '1' => 8,
                'u' => 10,
                '?' => 1,
                _ => null,
            };
            if (fields is not { } count)
            {
                continue;
            }

            var parts = record.Split(' ', count + 1);
            if (parts.Length == count + 1)
            {
                records.TryAdd(parts[count], record);
            }
        }

        return records;
    }

    /// <summary>
    /// The state of each of <paramref name="paths"/> (top-level relative; <paramref name="write"/>: the file blobs are
    /// stored). A path left out cannot be recorded: a conflict, a submodule or another mode, a folder, one the Windows
    /// rules refuse, one below a link (never read: git would read through it), or one that cannot be read.
    /// </summary>
    internal static async Task<Dictionary<string, PathState>> PathStatesAsync(
        IReadOnlyList<string> paths, bool write, GitOperations ops)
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

        var blobs = await HashesAsync(files.Select(file => (file.Path, file.Kind)).ToList(), write, ops)
            .ConfigureAwait(false);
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

    /// <summary><see cref="OperationKeyAsync"/>, null when git cannot tell either.</summary>
    private static async Task<OperationKey?> OperationKeyOrNullAsync(GitOperations ops)
    {
        try
        {
            return await OperationKeyAsync(ops).ConfigureAwait(false);
        }
        catch (Exception error) when (IsExpected(error))
        {
            return null;
        }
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
