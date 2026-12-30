// The journal of local operations, which undo and redo step through. Before and after each undoable operation
// GitOperations takes a snapshot of HEAD (its branch or detached commit), the local branches the operation touches, the
// index (as a tree from `write-tree`) and, for a discard, the content it throws away (`stash create` for tracked files,
// `hash-object -w` for untracked ones). The Rust core records its own operations; for the others recording is here. The
// core also reads the history, undoes and redoes (UNDO in histq_core.h; core/histq-core/src/ops/journal): only while the
// repository still is in the state an entry left it in, else it refuses instead of overwriting work.
//
// Storage: one JSON file per worktree (Swift's JSONEncoder shapes, dates as ISO 8601), at `Root\undo\<stateKey>.json`
// (FileFor). It holds object ids only: content lives as git objects. Nothing is written inside `.git` except through
// git's own object and ref commands. The journal adds no refs (a ref would keep its objects from `git gc` but would be
// pushed by `push --mirror` and shown by every `log --all`); objects it created are fresh, and `gc` prunes unreachable
// objects only after `gc.pruneExpire`.
//
// What a step would refuse is not recorded, so it never blocks the older history: every recorded path follows the
// Windows path rules on every host (RepoPath).
//
// Ported from UndoJournal.swift at fa39b0c: the core M3 needs (commit, amend, stage, unstage, discard; index, carry and
// discard modes; pending operations). The stash entries and the per-path states they record (M4) live in
// UndoJournal.Stash.cs, with the resolve entries (M7).
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>The cases of <see cref="UndoError"/>.</summary>
public enum UndoErrorKind
{
    /// <summary>GitOperations was made without a journal.</summary>
    NoJournal,
    NothingToUndo,
    NothingToRedo,

    /// <summary>The repository is not in the state the journal left it in (HEAD, a branch, the index or the discarded
    /// files changed since), so undoing or redoing would overwrite work.</summary>
    RepositoryChanged,

    /// <summary>A merge, rebase, cherry-pick, revert or patch apply is in progress.</summary>
    OperationInProgress,

    /// <summary><c>git gc</c> pruned an object the snapshot needs.</summary>
    ObjectsMissing,

    /// <summary>A path (<see cref="UndoError.Path"/>) that would be written outside the worktree, into a <c>.git</c>, or
    /// through a link.</summary>
    UnsafePath,

    /// <summary>The journal file holds something that is not a journal Histq wrote.</summary>
    UnreadableJournal,

    /// <summary>Windows refused to create the recorded symbolic link <see cref="UndoError.Path"/> (it needs Developer
    /// Mode or administrator rights).</summary>
    SymlinkNotAllowed,

    /// <summary>Git cannot bring a resolved file's conflict back (<c>checkout -m</c>): it has no record of it, or a side
    /// deleted it.</summary>
    ConflictGone,
}

/// <summary>Why an undo, a redo or a guarded file write was refused. Equal when the kind and path are equal.</summary>
public sealed class UndoError : Exception, IEquatable<UndoError>
{
    public UndoError(UndoErrorKind kind, string? path = null)
        : base(MessageFor(kind, path))
    {
        Kind = kind;
        Path = path;
    }

    public UndoErrorKind Kind { get; }

    /// <summary>The path of <see cref="UndoErrorKind.UnsafePath"/> and <see cref="UndoErrorKind.SymlinkNotAllowed"/>,
    /// raw (sanitize it for display).</summary>
    public string? Path { get; }

    public static UndoError UnsafePath(string path) => new(UndoErrorKind.UnsafePath, path);

    public bool Equals(UndoError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Path, other.Path, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as UndoError);

    public override int GetHashCode() => HashCode.Combine(Kind, Path is null ? 0 : StringComparer.Ordinal.GetHashCode(Path));

    /// <summary>A sentence for the UI (the path in it is raw).</summary>
    private static string MessageFor(UndoErrorKind kind, string? path) => kind switch
    {
        UndoErrorKind.NoJournal => "Undo is not available for this repository.",
        UndoErrorKind.NothingToUndo => "There is nothing to undo.",
        UndoErrorKind.NothingToRedo => "There is nothing to redo.",
        UndoErrorKind.RepositoryChanged =>
            "The repository changed since this operation (a commit, a staged file or a checkout Histq did not record, for example in a terminal), so it can no longer be undone or redone safely.",
        UndoErrorKind.OperationInProgress => "Finish or abort the merge, rebase, cherry-pick, revert or patch apply first.",
        UndoErrorKind.ObjectsMissing =>
            "Git has cleaned up the objects this operation needs (git gc), so it can no longer be undone or redone.",
        UndoErrorKind.UnsafePath => $"\"{path}\" would be written outside the repository.",
        UndoErrorKind.SymlinkNotAllowed =>
            $"Windows did not let Histq create the symbolic link \"{path}\" (it needs Developer Mode or administrator rights), so this operation cannot be undone.",
        UndoErrorKind.ConflictGone =>
            "Git cannot bring back this file's conflict (it has no record of it, or one side deleted the file), so its resolution cannot be undone.",
        _ => "The undo history of this repository cannot be read.",
    };
}

/// <summary>The reasons of <see cref="UndoJournal.NotUndoable"/> (the Mac's <c>reason</c>).</summary>
public static class NotUndoableReasons
{
    /// <summary>Why <paramref name="operation"/> cannot be undone, for the greyed Undo's tooltip.</summary>
    public static string Reason(this UndoJournal.NotUndoable operation) => operation switch
    {
        UndoJournal.NotUndoable.Push => "A push changed the remote; Histq cannot take it back.",
        UndoJournal.NotUndoable.Fetch => "A fetch only updates remote branches; there is nothing local to undo.",
        UndoJournal.NotUndoable.Pull => "A pull also fetched from the remote; Histq cannot take it back.",
        UndoJournal.NotUndoable.DeleteRemoteBranch =>
            "Deleting a remote branch changed the remote; Histq cannot take it back.",
        UndoJournal.NotUndoable.RenameRemoteBranch =>
            "Renaming a remote branch changed the remote; Histq cannot take it back.",
        UndoJournal.NotUndoable.DeleteRemoteTag => "Deleting a remote tag changed the remote; Histq cannot take it back.",
        UndoJournal.NotUndoable.PushTag => "Pushing a tag changed the remote; Histq cannot take it back.",
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
    };
}

public sealed partial class UndoJournal
{
    /// <summary>The operations the journal records.</summary>
    [JsonConverter(typeof(SwiftRawEnumConverter<Kind>))]
    public enum Kind
    {
        [JsonStringEnumMemberName("commit")] Commit,
        [JsonStringEnumMemberName("amend")] Amend,
        [JsonStringEnumMemberName("checkout")] Checkout,
        [JsonStringEnumMemberName("reset")] Reset,
        [JsonStringEnumMemberName("merge")] Merge,
        [JsonStringEnumMemberName("rebase")] Rebase,
        [JsonStringEnumMemberName("cherryPick")] CherryPick,
        [JsonStringEnumMemberName("revert")] Revert,
        [JsonStringEnumMemberName("am")] Am,
        [JsonStringEnumMemberName("createBranch")] CreateBranch,
        [JsonStringEnumMemberName("deleteBranch")] DeleteBranch,
        [JsonStringEnumMemberName("renameBranch")] RenameBranch,
        [JsonStringEnumMemberName("discard")] Discard,
        [JsonStringEnumMemberName("createTag")] CreateTag,
        [JsonStringEnumMemberName("deleteTag")] DeleteTag,
        [JsonStringEnumMemberName("stage")] Stage,
        [JsonStringEnumMemberName("unstage")] Unstage,
        [JsonStringEnumMemberName("stashSave")] StashSave,
        [JsonStringEnumMemberName("stashDrop")] StashDrop,
        [JsonStringEnumMemberName("stashApply")] StashApply,
        [JsonStringEnumMemberName("stashPop")] StashPop,
        [JsonStringEnumMemberName("resolve")] Resolve,
    }

    /// <summary>Operations that change something the journal cannot take back; <see cref="NotUndoableReasons.Reason"/>
    /// gives the greyed Undo's tooltip. Ported from UndoJournal.swift at 888c259 (NotUndoable, 74-90).</summary>
    public enum NotUndoable
    {
        Push,
        Fetch,
        Pull,
        DeleteRemoteBranch,
        RenameRemoteBranch,
        DeleteRemoteTag,
        PushTag,
    }

    /// <summary>How an operation moved the index and the working tree, which says how to move them back.</summary>
    [JsonConverter(typeof(SwiftRawEnumConverter<Mode>))]
    internal enum Mode
    {
        /// <summary>Only the index (commit, amend, stage): <c>read-tree &lt;tree&gt;</c>.</summary>
        [JsonStringEnumMemberName("index")] Index,

        /// <summary>Index and files together, carrying local changes: <c>read-tree -m -u &lt;current&gt;
        /// &lt;target&gt;</c>, which refuses rather than overwrite a changed file.</summary>
        [JsonStringEnumMemberName("carry")] Carry,

        /// <summary>Like <see cref="Carry"/>, plus content the operation threw away, restored from
        /// <see cref="Content"/>.</summary>
        [JsonStringEnumMemberName("discard")] Discard,
    }

    [JsonConverter(typeof(SwiftRawEnumConverter<FileKind>))]
    internal enum FileKind
    {
        [JsonStringEnumMemberName("regular")] Regular,
        [JsonStringEnumMemberName("executable")] Executable,
        [JsonStringEnumMemberName("symlink")] Symlink,
    }

    /// <summary>
    /// What a discard throws away: the tracked <paramref name="Paths"/> (literal pathspecs relative to the operations'
    /// folder, <c>.</c> for that folder) and, when it removes untracked files, the untracked files under
    /// <paramref name="UntrackedPaths"/>. <paramref name="WholeWorktree"/>: the tracked part is the whole worktree
    /// whatever the folder (<c>reset --hard</c>).
    /// </summary>
    internal sealed record ContentScope(
        IReadOnlyList<string> Paths, IReadOnlyList<string>? UntrackedPaths, bool WholeWorktree = false);

    internal sealed record Head(
        [property: JsonPropertyName("ref")] string? Ref = null,
        [property: JsonPropertyName("commit")] string? Commit = null);

    internal sealed record Upstream(
        [property: JsonPropertyName("remote")] string Remote,
        [property: JsonPropertyName("merge")] string Merge);

    /// <summary>A full branch ref (<c>refs/heads/x</c>) or tag ref; <paramref name="Oid"/> null when it does not exist;
    /// <paramref name="Upstream"/> only for branches an operation creates, deletes or renames.</summary>
    internal sealed record RefValue(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("oid")] string? Oid = null,
        [property: JsonPropertyName("upstream")] Upstream? Upstream = null);

    /// <summary>HEAD, the branches an operation touches and the index as a tree (<c>write-tree</c>).</summary>
    internal sealed record Snapshot(
        [property: JsonPropertyName("head")] Head Head,
        [property: JsonPropertyName("refs")] IReadOnlyList<RefValue> Refs,
        [property: JsonPropertyName("index")] string Index)
    {
        /// <summary>Same HEAD, branch commits and index (upstreams are restored, never compared).</summary>
        public bool Matches(Snapshot other) =>
            Head == other.Head && Index == other.Index
            && Refs.Select(r => (r.Name, r.Oid ?? "")).SequenceEqual(other.Refs.Select(r => (r.Name, r.Oid ?? "")));
    }

    /// <summary>A recorded untracked file. <paramref name="Directory"/>: a Windows symlink that pointed at a folder (it
    /// is made back as a folder link); left out otherwise, so the Mac's journal shape is kept.</summary>
    internal sealed record UntrackedFile(
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("blob")] string Blob,
        [property: JsonPropertyName("kind")] FileKind Kind,
        [property: JsonPropertyName("directory")] bool? Directory = null);

    /// <summary>
    /// The before-state of the files a discard touched, every path relative to the worktree's top level (a discard
    /// made from a subfolder comes back whole): <paramref name="Stash"/> is <c>stash create</c> of the tracked changes
    /// (null when there were none); <paramref name="RemovesUntracked"/>: redo removes the recorded untracked files
    /// again.
    /// </summary>
    internal sealed record Content(
        [property: JsonPropertyName("paths")] IReadOnlyList<string> Paths,
        [property: JsonPropertyName("untracked")] IReadOnlyList<UntrackedFile> Untracked,
        [property: JsonPropertyName("removesUntracked")] bool RemovesUntracked,
        [property: JsonPropertyName("stash")] string? Stash = null);

    /// <summary>One recorded operation (its stash fields are in UndoJournal.Stash.cs).</summary>
    public sealed partial class Entry
    {
        [JsonConstructor]
        internal Entry(
            Guid id, Kind kind, string title, DateTimeOffset date, Mode mode, Snapshot before, Snapshot after,
            Content? content = null, StashRef? stash = null, IReadOnlyList<StashedPath>? paths = null,
            bool? dropped = null)
        {
            Id = id;
            Kind = kind;
            Title = title;
            Date = date;
            Mode = mode;
            Before = before;
            After = after;
            Content = content;
            Stash = stash;
            Paths = paths;
            Dropped = dropped;
        }

        [JsonPropertyName("id")]
        public Guid Id { get; }

        [JsonPropertyName("kind")]
        public Kind Kind { get; }

        /// <summary>What the UI names it, raw, e.g. <c>Commit "Fix login"</c> (sanitize it for display).</summary>
        [JsonPropertyName("title")]
        public string Title { get; }

        [JsonPropertyName("date")]
        public DateTimeOffset Date { get; }

        [JsonInclude, JsonPropertyName("mode")]
        internal Mode Mode { get; }

        [JsonInclude, JsonPropertyName("before")]
        internal Snapshot Before { get; }

        [JsonInclude, JsonPropertyName("after")]
        internal Snapshot After { get; }

        [JsonInclude, JsonPropertyName("content")]
        internal Content? Content { get; }
    }

    /// <summary>An operation that stopped (conflicts, an <c>edit</c> stop) and becomes an entry once it completes;
    /// <paramref name="Operation"/> is the RepoState.Operation in progress when it stopped (<see cref="RepoState.Describe"/>).</summary>
    internal sealed record Pending(
        [property: JsonPropertyName("kind")] Kind Kind,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("mode")] Mode Mode,
        [property: JsonPropertyName("before")] Snapshot Before,
        [property: JsonPropertyName("operation")] string Operation);

    /// <summary>The journal file's content (its resolve lists are in UndoJournal.Stash.cs).</summary>
    public sealed partial class State
    {
        [JsonInclude, JsonRequired, JsonPropertyName("version")]
        internal int Version { get; set; } = 1;

        /// <summary>Oldest first; the last is undone next.</summary>
        [JsonInclude, JsonRequired, JsonPropertyName("undo")]
        internal List<Entry> UndoEntries { get; set; } = [];

        /// <summary>The last is redone next.</summary>
        [JsonInclude, JsonRequired, JsonPropertyName("redo")]
        internal List<Entry> RedoEntries { get; set; } = [];

        [JsonInclude, JsonPropertyName("pending")]
        internal Pending? Pending { get; set; }

        [JsonIgnore]
        public IReadOnlyList<Entry> Undo => UndoEntries;

        [JsonIgnore]
        public IReadOnlyList<Entry> Redo => RedoEntries;

        [JsonIgnore]
        public Entry? NextUndo => UndoEntries.Count > 0 ? UndoEntries[^1] : null;

        [JsonIgnore]
        public Entry? NextRedo => RedoEntries.Count > 0 ? RedoEntries[^1] : null;
    }

    internal enum Direction
    {
        Undo,
        Redo,
    }

    /// <summary>The state an operation starts from.</summary>
    internal abstract record Start;

    /// <summary>A new operation: its before-snapshot (with its discarded content).</summary>
    internal sealed record FreshStart(IReadOnlyList<string> Names, Snapshot Before, Content? Content) : Start;

    /// <summary>A merge, rebase, cherry-pick or revert was already in progress (<paramref name="Operation"/>, described);
    /// <paramref name="Completes"/>: the operation is a commit, continue or skip, which may complete it.</summary>
    internal sealed record ContinuingStart(string Operation, bool Completes) : Start;

    public UndoJournal(string file, int limit = 50)
    {
        File = file;
        Limit = limit;
    }

    /// <summary>The journal file (its folder is created on first write).</summary>
    public string File { get; }

    /// <summary>The most entries kept for undo.</summary>
    public int Limit { get; }

    /// <summary>The most a save writes: one that would pass it drops the oldest undo entries first, then the oldest
    /// redo entries. A larger file is still read.</summary>
    public const int MaxFileSize = 8 * 1024 * 1024;

    /// <summary>The most one new entry may take in the file; an operation whose entry is larger runs without one, so
    /// it never pushes the older history out.</summary>
    public const int MaxEntrySize = MaxFileSize / 4;

    /// <summary>The most tracked paths or untracked files one discard entry records; a discard with more still runs,
    /// without an entry, and a journal entry with more is refused.</summary>
    public const int MaxContentPaths = 20_000;

    /// <summary>Where the journal of the worktree at <paramref name="worktree"/> lives:
    /// <c>&lt;stateRoot&gt;\undo\&lt;stateKey&gt;.json</c> (<see cref="RepoKeys.StateKey"/>, which reads the disk).</summary>
    public static string FileFor(string stateRoot, string worktree) =>
        System.IO.Path.Combine(stateRoot, "undo", RepoKeys.StateKey(worktree) + ".json");

    /// <summary>The recorded history (empty when there is no file). Throws <see cref="UndoError"/>
    /// (<see cref="UndoErrorKind.UnreadableJournal"/>) when the file cannot be read or holds something else. A list
    /// longer than <see cref="Limit"/> keeps its last entries.</summary>
    public State Load()
    {
        try
        {
            return NativeCore.Call(
                CoreMessage.Request("undo.read", new { Journal = File, Limits = Limits(Limit) }),
                reply => StateOf(reply.Bytes));
        }
        catch (CoreException error)
        {
            throw OperationErrors.From(error);
        }
    }

    /// <summary>The LIMITS of histq_core.h.</summary>
    internal static object Limits(int entries) =>
        new { File = MaxFileSize, Entry = MaxEntrySize, ContentPaths = MaxContentPaths, Entries = entries };

    private static State StateOf(ReadOnlySpan<byte> history)
    {
        try
        {
            return SwiftJson.Deserialize<State>(history, SwiftJson.Iso8601Options);
        }
        catch (JsonException)
        {
            throw new UndoError(UndoErrorKind.UnreadableJournal);
        }
    }

    /// <summary>
    /// Writes the history atomically, at most <see cref="MaxFileSize"/>: while it would be larger, the oldest undo
    /// entries are dropped (never <paramref name="added"/>, the entry just recorded), then the oldest redo entries. Each
    /// entry is measured once. Throws <see cref="IOException"/> when nothing more can be dropped and it still does not
    /// fit (the file is then left as it was).
    /// </summary>
    internal void Save(State state, Entry? added = null)
    {
        var data = Serialize(state);
        if (data.Length > MaxFileSize)
        {
            var excess = (long)data.Length - MaxFileSize;
            foreach (var list in new[] { state.UndoEntries, state.RedoEntries })
            {
                while (excess > 0 && list.Count > 0 && !ReferenceEquals(list[0], added))
                {
                    // The entry and the comma after it.
                    excess -= SwiftJson.Serialize(list[0], SwiftJsonFormatting.None, SwiftJson.Iso8601Options).Length + 1;
                    list.RemoveAt(0);
                }
            }

            data = Serialize(state);
            if (data.Length > MaxFileSize)
            {
                throw new IOException("The undo history does not fit in its file.");
            }
        }

        AtomicFile.Write(File, data);
    }

    private static byte[] Serialize(State state) =>
        SwiftJson.Serialize(state, SwiftJsonFormatting.None, SwiftJson.Iso8601Options);

    // Recording (inside the operation's write lane).

    /// <summary>
    /// Takes the before-snapshot. Null when the operation cannot be journaled (the index has conflicts, the branch has
    /// no commit to stash against, a recorded path is unsafe...): it still runs, and the next undo refuses because the
    /// state moved on. <paramref name="noOperation"/>: the caller already found none of RepoState's marker files.
    /// </summary>
    internal async Task<Start?> BeginAsync(
        GitOperations ops, IReadOnlyList<string> refs, ContentScope? scope, bool completesOperation,
        bool noOperation = false)
    {
        RepoState.Operation operation;
        try
        {
            operation = noOperation
                ? RepoState.Operation.None
                : await RepoState.ReadOperationAsync(ops.Runner, ops.Cwd, ops.Env).ConfigureAwait(false);
        }
        catch (Exception error) when (IsExpected(error))
        {
            return null;
        }

        if (operation != RepoState.Operation.None)
        {
            return new ContinuingStart(RepoState.Describe(operation), completesOperation);
        }

        try
        {
            var names = refs.ToList();
            var head = await HeadAsync(ops).ConfigureAwait(false);
            if (head.Ref is { } headRef && headRef.StartsWith("refs/heads/", StringComparison.Ordinal)
                && !names.Contains(headRef))
            {
                names.Add(headRef);
            }

            var before = await CaptureAsync(ops, names, refs.ToHashSet(StringComparer.Ordinal), head).ConfigureAwait(false);
            var content = scope is null ? null : await CaptureContentAsync(ops, scope).ConfigureAwait(false);
            return new FreshStart(names, before, content);
        }
        catch (Exception error) when (IsExpected(error))
        {
            return null;
        }
    }

    /// <summary>
    /// Records the operation once it ran (<paramref name="succeeded"/> false when it threw). Never throws: the operation
    /// itself already happened, and a journal that cannot be written only means it cannot be undone.
    /// </summary>
    internal async Task FinishAsync(
        Start start, Kind kind, string title, Mode mode, IReadOnlyList<string> refs, bool succeeded, GitOperations ops)
    {
        try
        {
            await RecordAsync(start, kind, title, mode, refs, succeeded, ops).ConfigureAwait(false);
        }
        catch (Exception error) when (IsExpected(error))
        {
        }
    }

    private async Task RecordAsync(
        Start start, Kind kind, string title, Mode mode, IReadOnlyList<string> refs, bool succeeded, GitOperations ops)
    {
        // A fresh stage or unstage moved the index alone: only the index is read again (`after` keeps HEAD and refs).
        if (start is FreshStart { Before: var indexBefore } && kind is Kind.Stage or Kind.Unstage)
        {
            if (!succeeded)
            {
                return;
            }

            var index = (await ops.ExecAsync(["write-tree"]).ConfigureAwait(false)).Text.Trim();
            var moved = indexBefore with { Index = index };
            if (moved.Matches(indexBefore))
            {
                return;
            }

            var staged = LoadOrEmpty();
            var entry = new Entry(Guid.NewGuid(), kind, title, DateTimeOffset.UtcNow, mode, indexBefore, moved);
            if (Append(entry, staged))
            {
                Save(staged, entry);
            }

            return;
        }

        var operation = await RepoState.ReadOperationAsync(ops.Runner, ops.Cwd, ops.Env).ConfigureAwait(false);
        var state = LoadOrEmpty();
        Entry? added = null;
        switch (start)
        {
            case FreshStart fresh:
                if (operation != RepoState.Operation.None)
                {
                    // Stopped on conflicts or at an `edit`: keep the before-snapshot until it completes.
                    state.Pending = new Pending(kind, title, mode, fresh.Before, RepoState.Describe(operation));
                    break;
                }

                if (!succeeded)
                {
                    return;
                }

                var after = await CaptureAsync(ops, fresh.Names, refs.ToHashSet(StringComparer.Ordinal))
                    .ConfigureAwait(false);
                // An operation that changed nothing is not worth an entry.
                var discarded = fresh.Content is { } content && (content.Stash is not null || content.Untracked.Count > 0);
                if (after.Matches(fresh.Before) && !discarded)
                {
                    return;
                }

                added = new Entry(Guid.NewGuid(), kind, title, DateTimeOffset.UtcNow, mode, fresh.Before, after,
                    fresh.Content);
                if (!Append(added, state))
                {
                    return;
                }

                break;
            case ContinuingStart continuing:
                if (operation != RepoState.Operation.None || state.Pending is not { } pending)
                {
                    return;
                }

                // Only a commit, continue or skip that ends an operation of the kind that stopped completes its entry;
                // anything else that ended it (a hard reset, a discard) threw the operation away.
                if (!continuing.Completes || !succeeded || pending.Operation != continuing.Operation)
                {
                    state.Pending = null;
                    break;
                }

                var names = pending.Before.Refs.Select(r => r.Name).ToList();
                var upstreams = pending.Before.Refs.Where(r => r.Upstream is not null).Select(r => r.Name)
                    .ToHashSet(StringComparer.Ordinal);
                var completed = await CaptureAsync(ops, names, upstreams).ConfigureAwait(false);
                added = new Entry(Guid.NewGuid(), pending.Kind, pending.Title, DateTimeOffset.UtcNow, pending.Mode,
                    pending.Before, completed);
                if (!Append(added, state))
                {
                    // Too large to record: the operation completed all the same, so its pending entry goes.
                    state.Pending = null;
                    added = null;
                }

                break;
        }

        Save(state, added);
    }

    /// <summary>Forgets the pending operation and its resolved files (it was aborted). Never throws: an unreadable or
    /// unwritable file only keeps them, and the next recorded entry or a later step drops them.</summary>
    internal void ClearPending()
    {
        try
        {
            var state = Load();
            if (state.Pending is null && state.Resolves is null)
            {
                return;
            }

            state.Pending = null;
            state.Resolves = null;
            Save(state);
        }
        catch (Exception error) when (IsExpected(error))
        {
        }
    }

    /// <summary>The history, or an empty one when the file is unreadable (recording never fails on it).</summary>
    private State LoadOrEmpty()
    {
        try
        {
            return Load();
        }
        catch (UndoError)
        {
            return new State();
        }
    }

    /// <summary>Adds <paramref name="entry"/> on top of the undo list (keeping <see cref="Limit"/> entries) and
    /// clears the redo list and (unless <paramref name="keepingPending"/>) the pending operation; false, changing
    /// nothing, when the entry alone is larger than <see cref="MaxEntrySize"/>.</summary>
    internal bool Append(Entry entry, State state, bool keepingPending = false)
    {
        if (SwiftJson.Serialize(entry, SwiftJsonFormatting.None, SwiftJson.Iso8601Options).Length > MaxEntrySize)
        {
            return false;
        }

        state.UndoEntries.Add(entry);
        if (state.UndoEntries.Count > Limit)
        {
            state.UndoEntries.RemoveRange(0, state.UndoEntries.Count - Limit);
        }

        state.RedoEntries.Clear();
        if (!keepingPending)
        {
            state.Pending = null;
        }

        return true;
    }

    // Undo and redo.

    /// <summary>Moves the repository from the last entry's after-state back to its before-state (undo) or forward again
    /// (redo) and returns that entry, its snapshots empty. Inside the write lane. Checks everything first, so a refusal
    /// changes nothing. Takes no token: here a write is never cancelled.</summary>
    internal Task<Entry> StepAsync(Direction direction, GitOperations ops) =>
        ops.RunOpAsync(
            "undo.step", new() { ["direction"] = direction == Direction.Undo ? "undo" : "redo" },
            reply =>
            {
                var step = SwiftJson.Deserialize<Stepped>(reply.Json, SwiftJson.Iso8601Options);
                var unknown = new Snapshot(new Head(), [], "");
                return new Entry(step.Id, step.Kind, step.Title, step.Date, Mode.Index, unknown, unknown);
            }, journal: this, writes: true);

    private sealed record Stepped(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("kind")] Kind Kind,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("date")] DateTimeOffset Date);

    /// <summary>
    /// The recorded history as Undo and Redo see it: without the stage and unstage entries that the index moved on from
    /// and the resolved files of another operation, so the next titles name what Undo and Redo will do. Only reads, so
    /// it may run outside the write lane and <paramref name="ops"/> may have the read environment; it needs no journal.
    /// Throws <see cref="UndoError"/> as <see cref="Load"/> does, and git's own error when git fails.
    /// </summary>
    public Task<State> LoadAsync(GitOperations ops) =>
        ops.RunOpAsync("undo.load", new() { ["skip_stale"] = true }, reply => StateOf(reply.Bytes), journal: this);

    // Snapshots.

    /// <summary>HEAD's ref and commit from one <c>rev-parse</c> (detached: its ref line is <c>HEAD</c>); an unborn HEAD
    /// is read with <c>symbolic-ref</c> and <c>rev-parse --verify</c>.</summary>
    internal static async Task<Head> HeadAsync(GitOperations ops)
    {
        string[] lines = [];
        try
        {
            lines = (await ops.ExecAsync(["rev-parse", "HEAD", "--symbolic-full-name", "HEAD"]).ConfigureAwait(false))
                .Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (GitError)
        {
        }

        if (lines.Length == 2 && GitOperations.IsObjectID(lines[0])
            && (lines[1] == "HEAD" || lines[1].StartsWith("refs/", StringComparison.Ordinal)))
        {
            return new Head(lines[1] == "HEAD" ? null : lines[1], lines[0]);
        }

        var commit = Trimmed((await ops.ExecAsync(["rev-parse", "-q", "--verify", "HEAD"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false)).Text);
        var headRef = Trimmed((await ops.ExecAsync(["symbolic-ref", "-q", "HEAD"], allowedExitCodes: [0, 1])
            .ConfigureAwait(false)).Text);
        return new Head(headRef, commit);
    }

    /// <summary>
    /// HEAD, the branches <paramref name="names"/> (in that order) and the index; <paramref name="upstreamOf"/> lists the
    /// branches whose upstream is recorded too. Throws when the index has conflicts (<c>write-tree</c> refuses).
    /// </summary>
    internal static async Task<Snapshot> CaptureAsync(
        GitOperations ops, IReadOnlyList<string> names, IReadOnlySet<string> upstreamOf, Head? knownHead = null)
    {
        var head = knownHead ?? await HeadAsync(ops).ConfigureAwait(false);
        var oids = new Dictionary<string, string>(StringComparer.Ordinal);
        if (names.Count > 0)
        {
            // Patterns match a ref or a folder of refs: keep exact names only.
            var output = (await ops.ExecAsync(
                ["for-each-ref", "--format=%(objectname) %(refname)", "--end-of-options", .. names]).ConfigureAwait(false)).Text;
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(' ', 2);
                if (parts.Length == 2)
                {
                    oids[parts[1]] = parts[0];
                }
            }
        }

        var refs = new List<RefValue>();
        foreach (var name in names)
        {
            Upstream? upstream = null;
            if (upstreamOf.Contains(name) && oids.ContainsKey(name) && ShortBranch(name) is { } shortName)
            {
                var remote = await ConfigAsync($"branch.{shortName}.remote", ops).ConfigureAwait(false);
                var merge = await ConfigAsync($"branch.{shortName}.merge", ops).ConfigureAwait(false);
                // An upstream undo would refuse to write back (a URL as remote) is not recorded.
                if (remote is not null && merge is not null
                    && await IsValidUpstreamAsync(new Upstream(remote, merge), ops).ConfigureAwait(false))
                {
                    upstream = new Upstream(remote, merge);
                }
            }

            refs.Add(new RefValue(name, oids.GetValueOrDefault(name), upstream));
        }

        var index = (await ops.ExecAsync(["write-tree"]).ConfigureAwait(false)).Text.Trim();
        return new Snapshot(head, refs, index);
    }

    /// <summary>An upstream remote that can only be read as a remote's name: <c>.</c> or <c>[A-Za-z0-9._-]+</c> without
    /// a leading <c>.</c> or <c>-</c> and without <c>..</c>, never a URL or an option.</summary>
    internal static bool IsPlainRemote(string remote) =>
        remote == "."
        || (remote.Length > 0 && remote.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            && remote[0] is not ('.' or '-') && !remote.Contains("..", StringComparison.Ordinal));

    /// <summary>An upstream undo may write back: a plain remote and a branch ref <c>git check-ref-format</c> accepts.</summary>
    internal static async Task<bool> IsValidUpstreamAsync(Upstream upstream, GitOperations ops) =>
        IsPlainRemote(upstream.Remote) && upstream.Merge.StartsWith("refs/heads/", StringComparison.Ordinal)
        && await ops.CheckRefFormatAsync(upstream.Merge).ConfigureAwait(false);

    private static async Task<string?> ConfigAsync(string key, GitOperations ops) =>
        Trimmed((await ops.ExecAsync(["config", "--get", key], allowedExitCodes: [0, 1]).ConfigureAwait(false)).Text);

    /// <summary>
    /// Saves what a discard is about to throw away: tracked changes with <c>stash create</c> (which touches no ref),
    /// untracked files as blobs, every path relative to the worktree's top level. Fails on an unborn branch, and on an
    /// untracked path that is unsafe, lies under a link (git would read through it) or is not UTF-8.
    /// </summary>
    internal static async Task<Content> CaptureContentAsync(GitOperations cwdOps, ContentScope scope)
    {
        var (ops, prefix) = await TopLevelAsync(cwdOps).ConfigureAwait(false);
        // `.` is the folder of `cwd` itself; git normalizes any other path joined to the prefix.
        string FromTop(string path) => path == "." ? (prefix.Length == 0 ? "." : prefix[..^1]) : prefix + path;
        var paths = scope.WholeWorktree ? ["."] : scope.Paths.Select(FromTop).ToList();
        if (paths.Count > MaxContentPaths)
        {
            throw GitError.Other(0, "too many paths to record for undo");
        }

        // Recorded as git is given them (no normalizing, as on the Mac); one undo would refuse (Validate) is not
        // recorded at all, so the operation runs without an entry instead of blocking every older undo.
        if (paths.FirstOrDefault(path => !IsSafeTrackedPath(path)) is { } unsafePath)
        {
            throw UndoError.UnsafePath(unsafePath);
        }

        var stash = paths.Count == 0
            ? null
            : Trimmed((await ops.ExecAsync(["stash", "create"]).ConfigureAwait(false)).Text);
        var untracked = new List<UntrackedFile>();
        if (scope.UntrackedPaths?.Select(FromTop).ToList() is { Count: > 0 } untrackedPaths)
        {
            var listed = await ops.ExecAsync(
                ["--literal-pathspecs", "ls-files", "-z", "--others", "--exclude-standard", "--", .. untrackedPaths])
                .ConfigureAwait(false);
            // A nested repository shows as `dir/`; `clean -fd` keeps it, so the journal does too.
            var files = new List<(string Path, FileKind Kind)>();
            // Decoded strictly (RepoPath.ListedPaths): each path goes to FileKindOf's link guard.
            foreach (var path in RepoPath.ListedPaths(listed.Stdout))
            {
                if (path.EndsWith('/'))
                {
                    continue;
                }

                // The rule Validate applies, so no recorded file blocks the history later.
                if (!RepoPath.IsSafe(path, PathFlavor.Windows))
                {
                    throw UndoError.UnsafePath(path);
                }

                if (FileKindOf(ops.Cwd, path) is not { } kind)
                {
                    continue;
                }

                files.Add((path, kind));
            }

            if (files.Count > MaxContentPaths)
            {
                throw GitError.Other(0, "too many untracked files to record for undo");
            }

            var blobs = await HashesAsync(files, ops).ConfigureAwait(false);
            untracked = files.Zip(blobs, (file, blob) => new UntrackedFile(
                file.Path, blob, file.Kind,
                file.Kind == FileKind.Symlink && IsDirectoryLink(System.IO.Path.Combine(ops.Cwd, file.Path)) ? true : null))
                .ToList();
        }

        return new Content(paths, untracked, scope.UntrackedPaths is not null, stash);
    }

    /// <summary>
    /// The same operations run from the worktree's top level, and the folder of <c>ops.Cwd</c> inside it (<c>sub/</c>,
    /// or empty at the top). Inside the lane. A top level on a share or a device when <c>ops.Cwd</c> is not (a
    /// <c>core.worktree</c> that points there) throws <see cref="GitError"/>.
    /// </summary>
    internal static async Task<(GitOperations Ops, string Prefix)> TopLevelAsync(GitOperations ops)
    {
        var lines = (await ops.ExecAsync(["rev-parse", "--show-toplevel", "--show-prefix"]).ConfigureAwait(false))
            .Text.Split('\n');
        if (lines[0].Length == 0 || GitOperations.LocalPath(lines[0], ops.Cwd) is not { } top)
        {
            throw GitError.Other(0, "unexpected rev-parse output");
        }

        return (ops.InFolder(top), lines.Length > 1 ? lines[1] : "");
    }

    /// <summary>The kind of the worktree file at <paramref name="path"/> (top-level relative), its folders checked
    /// first (<see cref="RepoPath.CheckedFolders"/>); null when it is missing, a folder or anything else.</summary>
    private static FileKind? FileKindOf(string cwd, string path)
    {
        var full = RepoPath.CheckedFolders(cwd, path, create: false);
        switch (RepoPath.Lstat(full))
        {
            case RepoPath.EntryKind.Link:
                return FileKind.Symlink;
            case RepoPath.EntryKind.File:
                return !OperatingSystem.IsWindows()
                    && (System.IO.File.GetUnixFileMode(full) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute
                        | UnixFileMode.OtherExecute)) != 0
                    ? FileKind.Executable
                    : FileKind.Regular;
            default:
                return null;
        }
    }

    /// <summary>
    /// Stores worktree files as blobs and returns their ids. Regular files go to <c>hash-object --no-filters</c> (the
    /// bytes on disk, exactly as an undo writes them back) in batches of 200; a symlink is hashed as its target, read
    /// without following it (with <c>/</c>, as git stores it).
    /// </summary>
    private static async Task<List<string>> HashesAsync(
        IReadOnlyList<(string Path, FileKind Kind)> files, GitOperations ops)
    {
        var blobs = new string?[files.Count];
        var regular = Enumerable.Range(0, files.Count).Where(i => files[i].Kind != FileKind.Symlink).ToList();
        for (var start = 0; start < regular.Count; start += 200)
        {
            var batch = regular.Skip(start).Take(200).ToList();
            var output = (await ops.ExecAsync(
                    ["hash-object", "-w", "--no-filters", "--", .. batch.Select(i => files[i].Path)])
                .ConfigureAwait(false)).Text;
            var ids = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (ids.Length != batch.Count)
            {
                throw GitError.Other(0, "unexpected hash-object output");
            }

            for (var k = 0; k < batch.Count; k++)
            {
                blobs[batch[k]] = ids[k];
            }
        }

        for (var i = 0; i < files.Count; i++)
        {
            if (files[i].Kind != FileKind.Symlink)
            {
                continue;
            }

            var full = RepoPath.CheckedFolders(ops.Cwd, files[i].Path, create: false);
            var target = WorkspaceDisk.Host.LinkTarget(full) ?? throw UndoError.UnsafePath(files[i].Path);
            if (OperatingSystem.IsWindows())
            {
                target = target.Replace('\\', '/');
            }

            blobs[i] = Trimmed((await ops.ExecAsync(["hash-object", "-w", "--stdin"], Encoding.UTF8.GetBytes(target))
                .ConfigureAwait(false)).Text);
        }

        return blobs.Select(blob => blob ?? "").ToList();
    }

    // Validation of the untrusted file.

    /// <summary>
    /// Every ref, object id and HEAD target must look like what Histq writes, and every recorded untracked path must be
    /// safe by the Windows rules on every host, before any of it reaches git or the disk.
    /// </summary>
    internal static void Validate(Entry entry)
    {
        static bool ValidObject(string? oid) => oid is null || IsFullObjectID(oid);
        static bool ValidRef(string name, bool tags = false) =>
            (name.StartsWith("refs/heads/", StringComparison.Ordinal)
             || (tags && name.StartsWith("refs/tags/", StringComparison.Ordinal)))
            && !name.Any(c => c <= 0x20 || c == 0x7F);

        foreach (var snapshot in new[] { entry.Before, entry.After })
        {
            if (snapshot?.Head is not { } head || snapshot.Refs is null || snapshot.Index is null
                || !IsFullObjectID(snapshot.Index) || !ValidObject(head.Commit)
                || (head.Ref is { } headRef && !ValidRef(headRef))
                || !snapshot.Refs.All(r => r is not null && ValidRef(r.Name, tags: true) && ValidObject(r.Oid)))
            {
                throw new UndoError(UndoErrorKind.UnreadableJournal);
            }
        }

        foreach (var upstream in entry.Before.Refs.Concat(entry.After.Refs).Select(r => r.Upstream).OfType<Upstream>())
        {
            if (!IsPlainRemote(upstream.Remote) || !upstream.Merge.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                throw new UndoError(UndoErrorKind.UnreadableJournal);
            }
        }

        ValidateStash(entry);
        if (entry.Content is not { } content)
        {
            return;
        }

        if (!ValidObject(content.Stash) || content.Paths.Contains(null!) || content.Paths.Count > MaxContentPaths
            || content.Untracked.Count > MaxContentPaths
            || !content.Untracked.All(file => file is not null && IsFullObjectID(file.Blob)))
        {
            throw new UndoError(UndoErrorKind.UnreadableJournal);
        }

        // Checked before anything moves, so a refused path never leaves a half-done undo. A tracked path is `.` (the
        // whole worktree or the operations' folder) or a safe relative path, as restore and diff read them.
        if (content.Paths.FirstOrDefault(path => !IsSafeTrackedPath(path)) is { } unsafePath)
        {
            throw UndoError.UnsafePath(unsafePath);
        }

        if (content.Untracked.FirstOrDefault(file => !RepoPath.IsSafe(file.Path, PathFlavor.Windows)) is { } unsafeFile)
        {
            throw UndoError.UnsafePath(unsafeFile.Path);
        }
    }

    /// <summary>The errors a recording or a read for it may meet (Swift's <c>try?</c>); anything else is a bug and
    /// propagates.</summary>
    internal static bool IsExpected(Exception error) =>
        error is GitError or UndoError or GitOperationError or IOException or UnauthorizedAccessException
            or JsonException;

    /// <summary>A recorded tracked path: <c>.</c> (the whole worktree or the operations' folder) or a relative path
    /// <see cref="RepoPath.IsSafe"/> accepts by the Windows rules.</summary>
    private static bool IsSafeTrackedPath(string path) => path == "." || RepoPath.IsSafe(path, PathFlavor.Windows);

    /// <summary>A full object id, 40 (SHA-1) or 64 (SHA-256) hex digits: what git writes and the journal records (a
    /// short id is for typed input only).</summary>
    internal static bool IsFullObjectID(string text) => text.Length is 40 or 64 && GitOperations.IsObjectID(text);

    /// <summary>Whether <paramref name="full"/> is a Windows symlink to a folder (its own attributes, not followed); a
    /// symlink elsewhere has no such kind.</summary>
    private static bool IsDirectoryLink(string full)
    {
        if (!OperatingSystem.IsWindows() || RepoPath.Lstat(full) != RepoPath.EntryKind.Link)
        {
            return false;
        }

        try
        {
            return System.IO.File.GetAttributes(full).HasFlag(FileAttributes.Directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ShortBranch(string name) =>
        name.StartsWith("refs/heads/", StringComparison.Ordinal) ? name["refs/heads/".Length..] : null;

    internal static string? Trimmed(string text)
    {
        var value = text.Trim('\n', '\r');
        return value.Length == 0 ? null : value;
    }
}
