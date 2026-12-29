// Undo and redo of local operations. Before and after each undoable operation GitOperations takes a snapshot of HEAD
// (its branch or detached commit), the local branches the operation touches, the index (as a tree from `write-tree`)
// and, for a discard, the content it throws away (`stash create` for tracked files, `hash-object -w` for untracked
// ones). Undo puts the before-snapshot back, redo the after-snapshot, both only while the repository still is in the
// other snapshot's state: a commit made in a terminal (or anything else the journal did not see) makes them refuse with
// UndoErrorKind.RepositoryChanged instead of overwriting work.
//
// Storage: one JSON file per worktree (Swift's JSONEncoder shapes, dates as ISO 8601), at `Root\undo\<stateKey>.json`
// (FileFor). It holds object ids only: content lives as git objects. Nothing is written inside `.git` except through
// git's own object and ref commands. The journal adds no refs (a ref would keep its objects from `git gc` but would be
// pushed by `push --mirror` and shown by every `log --all`); objects it created are fresh, and `gc` prunes unreachable
// objects only after `gc.pruneExpire`, so undo and redo check every object they need first and refuse with
// ObjectsMissing rather than restore half a state.
//
// The file is untrusted (it lives outside the repo and could be edited): every ref, object id, path and HEAD target is
// checked before any of it reaches git or the disk, with the Windows path rules on every host (RepoPath), and a
// recorded untracked symlink is written only when its target is a plain relative path inside the worktree.
//
// Ported from UndoJournal.swift at fa39b0c: the core M3 needs (commit, amend, stage, unstage, discard; index, carry and
// discard modes; pending operations). The stash entries and the per-path states they record (M4) live in
// UndoJournal.Stash.cs, with the resolve entries and their step (M7).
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
        /// <summary>Same HEAD, branch commits and index (upstreams are restored, never compared);
        /// <paramref name="ignoringIndex"/>: HEAD and branches only.</summary>
        public bool Matches(Snapshot other, bool ignoringIndex = false) =>
            Head == other.Head && (ignoringIndex || Index == other.Index)
            && Refs.Select(r => (r.Name, r.Oid ?? "")).SequenceEqual(other.Refs.Select(r => (r.Name, r.Oid ?? "")));

        public string? OidOf(string name) => Refs.FirstOrDefault(r => r.Name == name)?.Oid;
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

        /// <summary>
        /// Undo and redo leave the index as it is (a commit, an amend): files staged since are no reason to refuse, so
        /// only HEAD and the branches are compared. A discard keeps the strict check: its content check compares the
        /// files with the index.
        /// </summary>
        internal bool KeepsIndex => Before.Index == After.Index && Mode != Mode.Discard;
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

    /// <summary>A journal file larger than this is not read (<see cref="UndoErrorKind.UnreadableJournal"/>); a save
    /// that would pass it drops the oldest undo entries first, then the oldest redo entries.</summary>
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

    /// <summary>The recorded history (empty when the file cannot be read, as when it does not exist yet). Throws
    /// <see cref="UndoError"/> (<see cref="UndoErrorKind.UnreadableJournal"/>) when it holds something else.</summary>
    /// <remarks>A file larger than <see cref="MaxFileSize"/> is refused; a list longer than <see cref="Limit"/> keeps
    /// its last entries.</remarks>
    public State Load()
    {
        byte[] data;
        try
        {
            using var stream = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxFileSize)
            {
                throw new UndoError(UndoErrorKind.UnreadableJournal);
            }

            data = new byte[stream.Length];
            stream.ReadExactly(data);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new State();
        }

        try
        {
            var state = SwiftJson.Deserialize<State>(data, SwiftJson.Iso8601Options);
            // A null element of a list is an error, as in Swift.
            if (state.Version == 1 && !state.UndoEntries.Contains(null!) && !state.RedoEntries.Contains(null!)
                && (state.Resolves is null
                    || (!state.Resolves.Undo.Contains(null!) && !state.Resolves.Redo.Contains(null!))))
            {
                Trim(state.UndoEntries);
                Trim(state.RedoEntries);
                return state;
            }
        }
        catch (JsonException)
        {
        }

        throw new UndoError(UndoErrorKind.UnreadableJournal);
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

    /// <summary>Keeps the last <see cref="Limit"/> entries of <paramref name="entries"/>.</summary>
    private void Trim(List<Entry> entries)
    {
        if (entries.Count > Limit)
        {
            entries.RemoveRange(0, entries.Count - Limit);
        }
    }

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

    // Undo and redo (inside the write lane).

    /// <summary>Moves the repository from the entry's after-state back to its before-state (undo) or forward again
    /// (redo). Checks everything first, so a refusal changes nothing.</summary>
    internal async Task<Entry> StepAsync(Direction direction, GitOperations ops)
    {
        var state = Load();
        // While an operation is in progress only its resolve entries step; another operation's are forgotten (with
        // this step's save).
        var key = await OperationKeyAsync(ops).ConfigureAwait(false);
        if (state.Resolves?.Operation != key)
        {
            state.Resolves = null;
        }

        if (key is not null)
        {
            var resolves = state.Resolves ?? throw new UndoError(UndoErrorKind.OperationInProgress);
            var stepped = await StepResolveAsync(direction, resolves, (await TopLevelAsync(ops).ConfigureAwait(false)).Ops)
                .ConfigureAwait(false);
            Save(state);
            return stepped;
        }

        // Saved only with the step: a refusal leaves the skipped entries in the file.
        await DropStaleAsync(direction, state, ops).ConfigureAwait(false);
        var entry = (direction == Direction.Undo ? state.NextUndo : state.NextRedo)
            ?? throw new UndoError(direction == Direction.Undo ? UndoErrorKind.NothingToUndo : UndoErrorKind.NothingToRedo);
        Validate(entry);
        await ValidateNamesAsync(entry, ops).ConfigureAwait(false);
        if (entry.Kind == Kind.Resolve)
        {
            // Recorded only in their own lists: one found here is not a journal Histq wrote.
            throw new UndoError(UndoErrorKind.UnreadableJournal);
        }

        if (IsStashKind(entry.Kind))
        {
            // Checks everything first too (no operation is in progress: checked above).
            await StepStashAsync(direction, entry, (await TopLevelAsync(ops).ConfigureAwait(false)).Ops)
                .ConfigureAwait(false);
            return SaveStepped(entry, direction, state);
        }

        var (from, to) = direction == Direction.Undo ? (entry.After, entry.Before) : (entry.Before, entry.After);
        var names = to.Refs.Select(r => r.Name).ToList();
        Snapshot current;
        try
        {
            current = await CaptureAsync(ops, names, new HashSet<string>()).ConfigureAwait(false);
        }
        catch (GitError error) when (error.Kind != GitErrorKind.RefusedPlace)
        {
            // `write-tree` fails on an index with conflicts: not the recorded state.
            throw new UndoError(UndoErrorKind.RepositoryChanged);
        }

        if (!current.Matches(from, ignoringIndex: entry.KeepsIndex))
        {
            throw new UndoError(UndoErrorKind.RepositoryChanged);
        }

        // The content's paths are top-level relative (`ops` may run in a subfolder).
        var root = entry.Content is null ? ops : (await TopLevelAsync(ops).ConfigureAwait(false)).Ops;
        // The objects first: the listings below read the stash and the index trees, which `git gc` may have pruned.
        await RequireObjectsAsync(to, direction == Direction.Undo ? entry.Content : null, ops).ConfigureAwait(false);
        await CheckWritesInsideAsync(entry, direction, from, to, root).ConfigureAwait(false);
        if (entry.Content is { } recorded)
        {
            var unchanged = direction == Direction.Undo
                ? await IsDiscardedAsync(recorded, root).ConfigureAwait(false)
                : await IsPresentAsync(recorded, root).ConfigureAwait(false);
            if (!unchanged)
            {
                throw new UndoError(UndoErrorKind.RepositoryChanged);
            }
        }

        if (direction == Direction.Undo && entry.Content is { } restored)
        {
            await CheckSymlinksAsync(restored.Untracked, root).ConfigureAwait(false);
        }

        var message = $"Histq: {(direction == Direction.Undo ? "undo" : "redo")} {RawKind(entry.Kind)}";
        if (direction == Direction.Redo && entry.Content is { } thrown)
        {
            // Throw the content away again first, so the files are clean when the index moves on.
            await DiscardAsync(thrown, root).ConfigureAwait(false);
        }

        if (from.Index != to.Index)
        {
            string[] readTree = entry.Mode == Mode.Index
                ? ["read-tree", to.Index]
                : ["read-tree", "-m", "-u", from.Index, to.Index];
            await ops.ExecAsync(readTree).ConfigureAwait(false);
        }

        await MoveRefsAsync(from, to, message, ops).ConfigureAwait(false);
        await MoveHeadAsync(from.Head, to.Head, message, ops).ConfigureAwait(false);
        if (direction == Direction.Undo && entry.Content is { } content)
        {
            await RestoreAsync(content, root).ConfigureAwait(false);
        }

        return SaveStepped(entry, direction, state);
    }

    /// <summary>Moves the stepped <paramref name="entry"/> to the other list and saves the history.</summary>
    private Entry SaveStepped(Entry entry, Direction direction, State state)
    {
        if (direction == Direction.Undo)
        {
            state.UndoEntries.RemoveAt(state.UndoEntries.Count - 1);
            state.RedoEntries.Add(entry);
        }
        else
        {
            state.RedoEntries.RemoveAt(state.RedoEntries.Count - 1);
            state.UndoEntries.Add(entry);
        }

        Save(state);
        return entry;
    }

    /// <summary>
    /// The recorded history as Undo and Redo see it: stage and unstage entries the index moved on from are left out
    /// (<see cref="DropStaleAsync"/>), so the next titles name what Undo and Redo will do. Only reads (the file and the
    /// index), so it may run outside the write lane; the file is not changed.
    /// </summary>
    public async Task<State> LoadAsync(GitOperations ops)
    {
        var state = Load();
        // Read only when there are some: the history is read with every status refresh.
        if (state.Resolves is { } resolves && await OperationKeyOrNullAsync(ops).ConfigureAwait(false) != resolves.Operation)
        {
            state.Resolves = null;
        }

        await DropStaleAsync(Direction.Undo, state, ops).ConfigureAwait(false);
        await DropStaleAsync(Direction.Redo, state, ops).ConfigureAwait(false);
        return state;
    }

    /// <summary>
    /// Drops the stage and unstage entries on top of <paramref name="direction"/>'s list whose index is no longer the
    /// current one: something Histq does not journal (line staging, a terminal <c>git add</c>) changed the index since.
    /// They recorded only the index, so they are left out instead of refused; the index itself is not touched.
    /// </summary>
    internal static async Task DropStaleAsync(Direction direction, State state, GitOperations ops)
    {
        var list = direction == Direction.Undo ? state.UndoEntries : state.RedoEntries;
        while (list.Count > 0 && list[^1] is { Kind: Kind.Stage or Kind.Unstage } entry
               && await IndexDiffersAsync(direction == Direction.Undo ? entry.After.Index : entry.Before.Index, ops)
                   .ConfigureAwait(false))
        {
            list.RemoveAt(list.Count - 1);
        }
    }

    /// <summary>Whether the index differs from <paramref name="tree"/> (<c>diff-index</c>, which writes nothing). True
    /// when git cannot compare (the tree was pruned); false for a tree that is no object id, which validation then
    /// refuses.</summary>
    private static async Task<bool> IndexDiffersAsync(string tree, GitOperations ops)
    {
        // The journal is untrusted: only a full object id reaches git.
        if (!IsFullObjectID(tree))
        {
            return false;
        }

        try
        {
            var result = await ops.ExecAsync(
                ["diff-index", "--cached", "--quiet", "--ignore-submodules=none", tree, "--"], allowedExitCodes: [0, 1])
                .ConfigureAwait(false);
            return result.ExitCode != 0;
        }
        catch (Exception error) when (IsExpected(error))
        {
            return true;
        }
    }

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

            var blobs = await HashesAsync(files, write: true, ops).ConfigureAwait(false);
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

    // Checks.

    /// <summary>The after-state of a discard: the tracked paths match the index and the removed untracked files are
    /// gone.</summary>
    private static async Task<bool> IsDiscardedAsync(Content content, GitOperations ops)
    {
        if (content.Paths.Count > 0)
        {
            var diff = await ops.ExecAsync(
                ["--literal-pathspecs", "diff", "--quiet", "--no-ext-diff", "--no-textconv", "--", .. content.Paths],
                allowedExitCodes: [0, 1]).ConfigureAwait(false);
            if (diff.ExitCode != 0)
            {
                return false;
            }
        }

        return content.Untracked.All(file =>
            RepoPath.Lstat(RepoPath.CheckedFolders(ops.Cwd, file.Path, create: false)) == RepoPath.EntryKind.Missing);
    }

    /// <summary>The before-state of a discard: the tracked paths still hold the stashed content and the untracked files
    /// are back with the same bytes.</summary>
    private static async Task<bool> IsPresentAsync(Content content, GitOperations ops)
    {
        if (content.Paths.Count > 0)
        {
            string[] source = content.Stash is { } stash ? [stash] : [];
            var diff = await ops.ExecAsync(
                ["--literal-pathspecs", "diff", "--quiet", "--no-ext-diff", "--no-textconv", .. source, "--",
                 .. content.Paths],
                allowedExitCodes: [0, 1]).ConfigureAwait(false);
            if (diff.ExitCode != 0)
            {
                return false;
            }
        }

        foreach (var file in content.Untracked)
        {
            var kind = FileKindOf(ops.Cwd, file.Path);
            if (kind is null || (kind == FileKind.Symlink) != (file.Kind == FileKind.Symlink)
                || (kind == FileKind.Symlink
                    && IsDirectoryLink(System.IO.Path.Combine(ops.Cwd, file.Path)) != (file.Directory == true)))
            {
                return false;
            }
        }

        var files = content.Untracked.Select(file => (file.Path, file.Kind)).ToList();
        var blobs = await HashesAsync(files, write: false, ops).ConfigureAwait(false);
        return blobs.SequenceEqual(content.Untracked.Select(file => file.Blob));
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
    /// The blob ids of worktree files (<paramref name="write"/>: stored too). Regular files go to <c>hash-object
    /// --no-filters</c> (the bytes on disk, exactly as restore writes them back) in batches of 200; a symlink is hashed
    /// as its target, read without following it (with <c>/</c>, as git stores it).
    /// </summary>
    private static async Task<List<string>> HashesAsync(
        IReadOnlyList<(string Path, FileKind Kind)> files, bool write, GitOperations ops)
    {
        string[] flags = write ? ["hash-object", "-w"] : ["hash-object"];
        var blobs = new string?[files.Count];
        var regular = Enumerable.Range(0, files.Count).Where(i => files[i].Kind != FileKind.Symlink).ToList();
        for (var start = 0; start < regular.Count; start += 200)
        {
            var batch = regular.Skip(start).Take(200).ToList();
            var output = (await ops.ExecAsync([.. flags, "--no-filters", "--", .. batch.Select(i => files[i].Path)])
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

            blobs[i] = Trimmed((await ops.ExecAsync([.. flags, "--stdin"], Encoding.UTF8.GetBytes(target))
                .ConfigureAwait(false)).Text);
        }

        return blobs.Select(blob => blob ?? "").ToList();
    }

    /// <summary>Refuses when <c>git gc</c> pruned an object the target state needs.</summary>
    private static async Task RequireObjectsAsync(Snapshot snapshot, Content? content, GitOperations ops)
    {
        var oids = snapshot.Refs.Select(r => r.Oid).OfType<string>().Append(snapshot.Index).ToList();
        if (snapshot.Head.Commit is { } commit)
        {
            oids.Add(commit);
        }

        if (content is not null)
        {
            if (content.Stash is { } stash)
            {
                oids.Add(stash);
            }

            oids.AddRange(content.Untracked.Select(file => file.Blob));
        }

        var input = Encoding.UTF8.GetBytes(string.Concat(oids.Select(oid => oid + "\n")));
        var output = (await ops.ExecAsync(["cat-file", "--batch-check"], input).ConfigureAwait(false)).Text;
        if (output.Split('\n').Any(line => line.EndsWith(" missing", StringComparison.Ordinal)))
        {
            throw new UndoError(UndoErrorKind.ObjectsMissing);
        }
    }

    /// <summary>
    /// Before anything moves: no file the step writes lies below a link (a folder swapped for a junction, or a tampered
    /// path such as <c>junc/x</c>), else <see cref="UndoErrorKind.UnsafePath"/> names it. Checked: every recorded tracked
    /// path but <c>.</c>; the files the stash restore (undo) or the discard again (redo) would write, listed by
    /// <c>git diff --name-only</c>, <c>.</c> included; and the files <c>read-tree -u</c> moves between the two index
    /// trees (carry and discard modes). A stash entry checks its recorded paths and the stash's listing instead
    /// (<see cref="CheckStashWritesInsideAsync"/>).
    /// </summary>
    private static async Task CheckWritesInsideAsync(
        Entry entry, Direction direction, Snapshot from, Snapshot to, GitOperations root)
    {
        // `--no-relative`: top-level paths whatever `diff.relative` says, as the walk starts there.
        string[] diff = ["--literal-pathspecs", "diff", "--name-only", "-z", "--no-renames", "--no-ext-diff", "--no-relative"];
        try
        {
            // By kind, never by the fields present: a tampered discard with a `stash` field keeps every check below.
            if (IsStashKind(entry.Kind))
            {
                // A stash step writes its recorded paths only: no index trees or discarded content to list.
                await CheckStashWritesInsideAsync(entry, root).ConfigureAwait(false);
                return;
            }

            if (entry.Content is { Paths.Count: > 0 } content)
            {
                if (content.Paths.FirstOrDefault(path => path != "." && RepoPath.IsBelowLink(root.Cwd, path)) is { } linked)
                {
                    throw UndoError.UnsafePath(linked);
                }

                if (direction == Direction.Redo)
                {
                    await root.RequireWritesInsideAsync([.. diff, "--", .. content.Paths]).ConfigureAwait(false);
                }
                else if (content.Stash is { } stash)
                {
                    await root.RequireWritesInsideAsync([.. diff, stash, "--", .. content.Paths]).ConfigureAwait(false);
                }
            }

            if (entry.Mode != Mode.Index && from.Index != to.Index)
            {
                await root.RequireWritesInsideAsync(
                    ["diff-tree", "-r", "--name-only", "-z", "--no-renames", "--no-relative", from.Index, to.Index])
                    .ConfigureAwait(false);
            }
        }
        catch (GitOperationError error)
            when (error.Kind is GitOperationErrorKind.PathInsideLink or GitOperationErrorKind.UnreadablePath)
        {
            throw UndoError.UnsafePath(error.Value);
        }
    }

    /// <summary>
    /// Before anything moves: every recorded untracked symlink an undo writes back has a target that stays a plain
    /// relative path (else <see cref="UndoErrorKind.UnsafePath"/>), and Windows lets this process create symlinks (else
    /// <see cref="UndoErrorKind.SymlinkNotAllowed"/>), so neither refusal leaves a half-done undo.
    /// </summary>
    private static async Task CheckSymlinksAsync(IEnumerable<UntrackedFile> files, GitOperations ops)
    {
        var links = files.Where(file => file.Kind == FileKind.Symlink).ToList();
        foreach (var link in links)
        {
            await LinkTargetAsync(link, ops).ConfigureAwait(false);
        }

        // Probes each kind the undo makes (Windows tells a folder link from a file link).
        foreach (var kind in links.GroupBy(link => link.Directory == true))
        {
            if (!CanCreateSymlinks(kind.Key))
            {
                throw new UndoError(UndoErrorKind.SymlinkNotAllowed, kind.First().Path);
            }
        }
    }

    /// <summary>The target stored in a recorded symlink's blob; <see cref="UndoErrorKind.UnsafePath"/> when it is not
    /// a plain relative path: empty, absolute, with a drive or any colon, a UNC or device path, a <c>..</c> component
    /// (either separator), a NUL, or any component <see cref="RepoPath.IsSafe"/> refuses by the Windows rules
    /// (<c>.git</c>, a reserved device name, a trailing dot or space).</summary>
    private static async Task<string> LinkTargetAsync(UntrackedFile link, GitOperations ops)
    {
        var target = Encoding.UTF8.GetString(
            (await ops.ExecAsync(["cat-file", "blob", link.Blob]).ConfigureAwait(false)).Stdout);
        var safe = target.Length > 0 && target[0] is not ('/' or '\\')
            && !target.Contains(':', StringComparison.Ordinal) && !target.Contains('\0', StringComparison.Ordinal)
            && !PathFlavor.Windows.IsUncOrDevice(target) && !RepoPath.Parts(target, PathFlavor.Windows).Contains("..")
            && RepoPath.IsSafe(target, PathFlavor.Windows);
        return safe ? target : throw UndoError.UnsafePath(link.Path);
    }

    /// <summary>Whether this process may create a symlink (a folder link when <paramref name="directory"/>): always
    /// off Windows; on Windows only with Developer Mode or administrator rights, probed with a throwaway link of that
    /// kind in the temp folder.</summary>
    private static bool CanCreateSymlinks(bool directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        var probe = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"histq-link-{Guid.NewGuid():N}");
        try
        {
            if (directory)
            {
                Directory.CreateSymbolicLink(probe, "histq-probe-target");
                Directory.Delete(probe);
            }
            else
            {
                System.IO.File.CreateSymbolicLink(probe, "histq-probe-target");
                System.IO.File.Delete(probe);
            }

            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Moving refs, HEAD and files.

    /// <summary>One <c>update-ref --stdin</c> transaction, each change checked against the current value; then the
    /// upstream of every branch that comes back, and the config section of every branch that goes away.</summary>
    private static async Task MoveRefsAsync(Snapshot from, Snapshot to, string message, GitOperations ops)
    {
        var commands = new StringBuilder();
        foreach (var target in to.Refs)
        {
            var old = from.OidOf(target.Name);
            switch (old, target.Oid)
            {
                case (null, null):
                    continue;
                case ({ } was, null):
                    commands.Append($"delete {target.Name} {was}\n");
                    break;
                case (null, { } now):
                    commands.Append($"create {target.Name} {now}\n");
                    break;
                case ({ } was, { } now) when was != now:
                    commands.Append($"update {target.Name} {now} {was}\n");
                    break;
            }
        }

        if (commands.Length == 0)
        {
            return;
        }

        await ops.ExecAsync(["update-ref", "-m", message, "--stdin"], Encoding.UTF8.GetBytes(commands.ToString()))
            .ConfigureAwait(false);
        foreach (var target in to.Refs.Where(r => (from.OidOf(r.Name) is null) != (r.Oid is null)))
        {
            if (ShortBranch(target.Name) is not { } shortName)
            {
                continue;
            }

            if (target.Oid is null)
            {
                // Best effort: the section may not exist.
                try
                {
                    await ops.ExecAsync(["config", "--remove-section", $"branch.{shortName}"], allowedExitCodes: [0, 1, 128])
                        .ConfigureAwait(false);
                }
                catch (GitError)
                {
                }
            }
            else if (target.Upstream is { } upstream)
            {
                await ops.ExecAsync(["config", $"branch.{shortName}.remote", upstream.Remote]).ConfigureAwait(false);
                await ops.ExecAsync(["config", $"branch.{shortName}.merge", upstream.Merge]).ConfigureAwait(false);
            }
        }
    }

    private static async Task MoveHeadAsync(Head from, Head to, string message, GitOperations ops)
    {
        if (to.Ref is { } headRef)
        {
            if (from.Ref != headRef)
            {
                await ops.ExecAsync(["symbolic-ref", "-m", message, "HEAD", headRef]).ConfigureAwait(false);
            }
        }
        else if (to.Commit is { } commit && (from.Ref is not null || from.Commit != commit))
        {
            await ops.ExecAsync(["update-ref", "--no-deref", "-m", message, "HEAD", commit]).ConfigureAwait(false);
        }
    }

    /// <summary>Undo of a discard: the tracked paths from the stash's tree, the untracked files from their blobs.</summary>
    private static async Task RestoreAsync(Content content, GitOperations ops)
    {
        if (content.Stash is { } stash && content.Paths.Count > 0)
        {
            await ops.ExecAsync(
                ["--literal-pathspecs", "restore", $"--source={stash}", "--worktree", "--", .. content.Paths])
                .ConfigureAwait(false);
        }

        foreach (var file in content.Untracked)
        {
            await WriteFileAsync(file, RepoPath.SafeFileForWrite(ops.Cwd, file.Path), ops).ConfigureAwait(false);
        }
    }

    /// <summary>Writes the recorded file at <paramref name="full"/> (from <see cref="RepoPath.SafeFileForWrite"/>; a
    /// symlink needs the place free). A symlink Windows refuses to create throws
    /// <see cref="UndoErrorKind.SymlinkNotAllowed"/>.</summary>
    private static async Task WriteFileAsync(UntrackedFile file, string full, GitOperations ops)
    {
        if (file.Kind == FileKind.Symlink)
        {
            var target = await LinkTargetAsync(file, ops).ConfigureAwait(false);
            try
            {
                var native = OperatingSystem.IsWindows() ? target.Replace('/', '\\') : target;
                if (file.Directory == true && OperatingSystem.IsWindows())
                {
                    Directory.CreateSymbolicLink(full, native);
                }
                else
                {
                    System.IO.File.CreateSymbolicLink(full, native);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new UndoError(UndoErrorKind.SymlinkNotAllowed, file.Path);
            }

            return;
        }

        var data = (await ops.ExecAsync(["cat-file", "blob", file.Blob]).ConfigureAwait(false)).Stdout;
        AtomicFile.Write(full, data);
        if (!OperatingSystem.IsWindows())
        {
            // 644 or 755 (AtomicFile makes it 600).
            System.IO.File.SetUnixFileMode(full, file.Kind == FileKind.Executable ? (UnixFileMode)0b111_101_101 : (UnixFileMode)0b110_100_100);
        }
    }

    /// <summary>Redo of a discard: the tracked paths from the index again, the recorded untracked files removed (a
    /// symlink as the link itself, never what it points at).</summary>
    private static async Task DiscardAsync(Content content, GitOperations ops)
    {
        if (content.Paths.Count > 0)
        {
            await ops.ExecAsync(["--literal-pathspecs", "restore", "--worktree", "--", .. content.Paths])
                .ConfigureAwait(false);
        }

        if (!content.RemovesUntracked)
        {
            return;
        }

        foreach (var file in content.Untracked)
        {
            var full = RepoPath.CheckedFolders(ops.Cwd, file.Path, create: false);
            if (IsDirectoryLink(full))
            {
                Directory.Delete(full);
            }
            else
            {
                System.IO.File.Delete(full);
            }
        }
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

    /// <summary>The checks of <see cref="Validate"/> that need git: every branch is a name <c>git branch</c> accepts,
    /// every tag one <c>git tag</c> accepts, and every upstream's merge ref passes <c>git check-ref-format</c>.</summary>
    internal static async Task ValidateNamesAsync(Entry entry, GitOperations ops)
    {
        Snapshot[] snapshots = [entry.Before, entry.After];
        var names = snapshots.SelectMany(s => s.Refs.Select(r => r.Name).Append(s.Head.Ref)).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (ShortBranch(name) is { } branch && await IsAcceptedAsync(() => ops.ValidateBranchNameAsync(branch)).ConfigureAwait(false))
            {
                continue;
            }

            // Validate already keeps tags out of HEAD.
            if (!name.StartsWith("refs/tags/", StringComparison.Ordinal)
                || !await IsAcceptedAsync(() => ops.ValidateTagNameAsync(name["refs/tags/".Length..])).ConfigureAwait(false))
            {
                throw new UndoError(UndoErrorKind.UnreadableJournal);
            }
        }

        foreach (var upstream in snapshots.SelectMany(s => s.Refs).Select(r => r.Upstream).OfType<Upstream>())
        {
            if (!await IsValidUpstreamAsync(upstream, ops).ConfigureAwait(false))
            {
                throw new UndoError(UndoErrorKind.UnreadableJournal);
            }
        }
    }

    private static async Task<bool> IsAcceptedAsync(Func<Task> validation)
    {
        try
        {
            await validation().ConfigureAwait(false);
            return true;
        }
        catch (GitOperationError)
        {
            return false;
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

    /// <summary>The kind as the journal file stores it (<c>cherryPick</c>).</summary>
    private static string RawKind(Kind kind) => JsonSerializer.Serialize(kind).Trim('"');

    internal static string? Trimmed(string text)
    {
        var value = text.Trim('\n', '\r');
        return value.Length == 0 ? null : value;
    }
}
