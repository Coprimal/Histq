// The journal of local operations, which undo and redo step through. The Rust core records the operations, undoes and
// redoes them, and reads the file (UNDO in histq_core.h; core/histq-core/src/ops/journal). Here are the two reads whose
// titles and kinds the app's menus show, the step, and the shape of the file.
//
// Storage: one JSON file per worktree (Swift's JSONEncoder shapes, dates as ISO 8601), at `Root\undo\<stateKey>.json`
// (FileFor). It holds object ids only: content lives as git objects.
//
// Ported from UndoJournal.swift at fa39b0c. The stash entries and the per-path states they record are in
// UndoJournal.Stash.cs, with the resolve entries.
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
        [property: JsonPropertyName("index")] string Index);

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
}
