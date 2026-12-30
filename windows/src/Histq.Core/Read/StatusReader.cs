// Reads the working tree status: the branch header and one entry per changed, renamed, conflicted or untracked path. The
// Rust core (core/histq-core/src/read/status.rs) runs git and parses its output; this makes the entries of the result.
// Paths are git's own (never quoted, forward slashes, relative to the root), so names such as `-rf` or names with spaces
// come through unchanged.
//
// Also holds `CoreReads`, what the readers share whose git the core runs.
using System.Threading.Channels;
using PackedRange = Histq.Core.LogReader.PackedRange;

namespace Histq.Core;

/// <summary>The branch header of a status.</summary>
/// <param name="Commit">The HEAD commit; null on an unborn branch (<c>(initial)</c>).</param>
/// <param name="Name">The branch name; null when HEAD is detached.</param>
/// <param name="Upstream">The short upstream name, e.g. <c>origin/main</c>.</param>
/// <param name="Ahead">Commits ahead of the upstream; null without one (or when it is gone).</param>
/// <param name="Behind">Commits behind the upstream; null without one (or when it is gone).</param>
public sealed record WorkingStatusBranch(string? Commit, string? Name, string? Upstream, int? Ahead, int? Behind);

/// <param name="Entries">In git's order.</param>
public sealed record WorkingStatus(WorkingStatusBranch Branch, IReadOnlyList<StatusEntry> Entries)
{
    /// <summary>Why git was not asked (<see cref="GitErrorKind.RefusedPlace"/>): the changes are not known then, and
    /// <see cref="Entries"/> is empty.</summary>
    public GitError? Refusal { get; init; }

    public IReadOnlyList<StatusEntry> Conflicted => Entries.Where(entry => entry.Kind == StatusEntryKind.Unmerged).ToList();

    /// <summary>Entries with a change in the index (staged).</summary>
    public IReadOnlyList<StatusEntry> Staged => Entries.Where(entry => entry.IsStaged).ToList();

    /// <summary>Tracked entries with a change in the working tree (unstaged), conflicts excluded.</summary>
    public IReadOnlyList<StatusEntry> Unstaged => Entries.Where(entry => entry.IsUnstaged).ToList();

    public IReadOnlyList<StatusEntry> Untracked =>
        Entries.Where(entry => entry.Kind == StatusEntryKind.Untracked).ToList();

    public bool Equals(WorkingStatus? other) =>
        other is not null && Branch == other.Branch && Entries.SequenceEqual(other.Entries)
        && Equals(Refusal, other.Refusal);

    public override int GetHashCode() => HashCode.Combine(Branch, Entries.Count);

    /// <summary>
    /// Whether an open <paramref name="file"/> of the working changes must follow the new status: its own entry (by its
    /// path, or a rename's old path) is another one in <paramref name="after"/> than in <paramref name="before"/>. Never
    /// for a <see cref="Refusal"/>, which says nothing about the file, so what is open stays; the next status that is
    /// known counts as another one, whatever it says.
    /// </summary>
    public static bool HasOtherEntry(WorkingStatus? before, WorkingStatus? after, FileChange file) =>
        after?.Refusal is null
        && (before?.Refusal is not null || !SameEntry(EntryOf(before, file), EntryOf(after, file)));

    private static StatusEntry? EntryOf(WorkingStatus? status, FileChange file) =>
        status?.Entries.FirstOrDefault(entry => string.Equals(entry.Path, file.Path, StringComparison.Ordinal))
        ?? (file.OriginalPath is { } original
            ? status?.Entries.FirstOrDefault(entry => string.Equals(entry.Path, original, StringComparison.Ordinal))
            : null);

    /// <summary>The same kind, sides and original path (or no entry in both).</summary>
    private static bool SameEntry(StatusEntry? a, StatusEntry? b) =>
        a is null || b is null
            ? a is null && b is null
            : a.Kind == b.Kind && a.Index == b.Index && a.Worktree == b.Worktree && a.IsSubmodule == b.IsSubmodule
              && string.Equals(a.OriginalPath, b.OriginalPath, StringComparison.Ordinal);
}

/// <summary>The kind of a <see cref="StatusEntry"/>.</summary>
public enum StatusEntryKind
{
    Ordinary,

    /// <summary>Staged rename or copy (<c>git mv</c>, or detected in the index); <see cref="StatusEntry.OriginalPath"/> is set.</summary>
    Renamed,
    Copied,

    /// <summary>A conflict; <see cref="StatusEntry.Index"/>/<see cref="StatusEntry.Worktree"/> hold git's two letters
    /// (<c>UU</c>, <c>AA</c>, <c>DU</c>, <c>UD</c>, <c>AU</c>, <c>UA</c>, <c>DD</c>).</summary>
    Unmerged,
    Untracked,
    Ignored,
}

/// <summary>git's one-letter change code for one side of an entry; <c>(char)change</c> is the letter.</summary>
public enum StatusEntryChange : ushort
{
    Unmodified = '.',
    Modified = 'M',
    TypeChanged = 'T',
    Added = 'A',
    Deleted = 'D',
    Renamed = 'R',
    Copied = 'C',
    Unmerged = 'U',
}

/// <param name="OriginalPath">The path before a rename or copy.</param>
/// <param name="Index">The staged side (<c>X</c>). <see cref="StatusEntryChange.Unmodified"/> for untracked and ignored
/// entries.</param>
/// <param name="Worktree">The working tree side (<c>Y</c>). <see cref="StatusEntryChange.Unmodified"/> for untracked
/// and ignored entries.</param>
/// <param name="IsSubmodule">A submodule (<c>S...</c> in git's <c>&lt;sub&gt;</c> field).</param>
/// <param name="Similarity">The rename or copy score, e.g. <c>R100</c> gives 100.</param>
public sealed record StatusEntry(
    StatusEntryKind Kind,
    string Path,
    string? OriginalPath = null,
    StatusEntryChange Index = StatusEntryChange.Unmodified,
    StatusEntryChange Worktree = StatusEntryChange.Unmodified,
    bool IsSubmodule = false,
    int? Similarity = null)
{
    /// <summary>Untracked and ignored entries are unmodified on both sides, so neither is staged nor unstaged.</summary>
    public bool IsStaged => Kind != StatusEntryKind.Unmerged && Index != StatusEntryChange.Unmodified;

    public bool IsUnstaged => Kind != StatusEntryKind.Unmerged && Worktree != StatusEntryChange.Unmodified;
}

public static class StatusReader
{
    /// <summary>
    /// The arguments of the core's read. <c>--ignore-submodules=dirty</c>: git never recurses into a submodule's working
    /// tree (whose config could name other filters); submodule commit changes still show.
    /// </summary>
    public static IReadOnlyList<string> Arguments { get; } =
    [
        "status", "--porcelain=v2", "-z", "--branch", "--untracked-files=all", "--ignore-submodules=dirty",
    ];

    /// <summary>
    /// Reads the status of the worktree at <paramref name="cwd"/>. <paramref name="env"/> must be the read environment
    /// built by <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws
    /// <see cref="GitError"/>.
    /// </summary>
    public static Task<WorkingStatus> ReadAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        CoreReads.RunAsync("status.read", git => new { git }, Unpack, runner, cwd, env, ct);

    private static WorkingStatus Unpack(CoreView reply)
    {
        const int headerSize = 48;
        const int entrySize = 32;
        var header = reply.Read<PackedStatus>(0);
        var entries = new StatusEntry[header.Count];
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = reply.Read<PackedEntry>(headerSize + (i * entrySize));
            // The kinds have the order of StatusEntryKind, and the letters are those of StatusEntryChange.
            entries[i] = new StatusEntry(
                (StatusEntryKind)entry.Kind, reply.Text(entry.Path), reply.TextOrNull(entry.OriginalPath),
                (StatusEntryChange)entry.Index, (StatusEntryChange)entry.Worktree, IsSubmodule: (entry.Flags & 1) != 0,
                (entry.Flags & 2) != 0 ? CoreReads.Int32(entry.Similarity) : null);
        }

        return new WorkingStatus(
            new WorkingStatusBranch(
                reply.TextOrNull(header.Commit), reply.TextOrNull(header.Branch), reply.TextOrNull(header.Upstream),
                (header.Flags & 1) != 0 ? CoreReads.Int32(header.Ahead) : null,
                (header.Flags & 2) != 0 ? CoreReads.Int32(header.Behind) : null),
            entries);
    }

    /// <summary>The start of <c>STATUS</c> of histq_core.h.</summary>
    private readonly record struct PackedStatus(
        long Ahead, long Behind, PackedRange Commit, PackedRange Branch, PackedRange Upstream, uint Flags, int Count);

    private readonly record struct PackedEntry(
        long Similarity, PackedRange Path, PackedRange OriginalPath, byte Kind, byte Index, byte Worktree, byte Zero,
        uint Flags);
}

/// <summary>What the readers and the patches share whose git the Rust core runs (THE READERS and DIFFS AND PATCHES of
/// histq_core.h).</summary>
internal static class CoreReads
{
    /// <summary>
    /// Runs the op <paramref name="name"/> to its end and makes its value with <paramref name="unpack"/>.
    /// <paramref name="request"/> makes the request of its <c>GIT</c>, and <paramref name="onItem"/> gets the items with
    /// data, on a thread of the core. <paramref name="bytes"/> is the byte section of the request. Throws what
    /// <paramref name="mapError"/> makes of the core's error, else <see cref="GitError"/>, and
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled, once git is gone; with
    /// <paramref name="writes"/> only as <see cref="NativeCore.WriteAsync"/> does.
    /// </summary>
    public static async Task<T> RunAsync<T>(
        string name, Func<GitRunner.GitRequest, object> request, Func<CoreView, T> unpack, GitRunner runner, string cwd,
        IReadOnlyDictionary<string, string> env, CancellationToken ct, Action<CoreView>? onItem = null,
        byte[]? bytes = null, Func<CoreException, Exception?>? mapError = null, bool writes = false)
    {
        ct.ThrowIfCancellationRequested();
        var observer = GitRunner.ProcessObserver;
        var git = runner.LogRequest(cwd, env, isObserved: observer is not null);
        try
        {
            var message = CoreMessage.Request(name, request(git), bytes);
            void Item(CoreView item) => Take(item, observer, onItem);
            return writes
                ? unpack((await NativeCore.WriteAsync(message, ct, Item, runner.Started).ConfigureAwait(false)).View)
                : await NativeCore.RunAsync(message, reply => unpack(reply.View), ct, Item, runner.Started)
                    .ConfigureAwait(false);
        }
        catch (CoreException error)
        {
            throw mapError?.Invoke(error) ?? GitError.From(error);
        }
    }

    /// <summary>The items with data of the op <paramref name="name"/>, as <see cref="NativeCore.StreamAsync"/> gives
    /// them: <paramref name="onItem"/> makes the elements. Call it from an async iterator, which starts nothing before it
    /// is enumerated. <paramref name="mapError"/> may change the <see cref="GitError"/> it throws.</summary>
    public static IAsyncEnumerable<T> StreamAsync<T>(
        string name, Func<GitRunner.GitRequest, object> request, Action<CoreView, ChannelWriter<T>> onItem,
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct,
        Func<GitError, GitError>? mapError = null)
    {
        ct.ThrowIfCancellationRequested();
        var observer = GitRunner.ProcessObserver;
        var git = runner.LogRequest(cwd, env, isObserved: observer is not null);
        return NativeCore.StreamAsync<T>(
            CoreMessage.Request(name, request(git)),
            (item, elements) => Take(item, observer, data => onItem(data, elements)), ct, runner.Started,
            error =>
            {
                if (error is not CoreException core)
                {
                    return error;
                }

                var failure = GitError.From(core);
                return mapError is null ? failure : mapError(failure);
            });
    }

    /// <summary>Only the report of a git that ended has no bytes.</summary>
    private static void Take(
        CoreView item, Action<string, double, string, int, int?>? observer, Action<CoreView>? onItem)
    {
        if (!item.Bytes.IsEmpty)
        {
            onItem?.Invoke(item);
        }
        else if (observer is not null)
        {
            GitRunner.Report(item, observer);
        }
    }

    /// <summary>The text at <paramref name="range"/>, invalid UTF-8 replaced.</summary>
    public static string Text(this CoreView reply, PackedRange range) => reply.Text(range.Start, range.Count);

    /// <summary>The same for a text that may be missing, which is not the same as an empty one.</summary>
    public static string? TextOrNull(this CoreView reply, PackedRange range) =>
        range.Start == 0 ? null : reply.Text(range);

    /// <summary>A count of the core, which has 64 bits; null for one that does not fit here.</summary>
    public static int? Int32(long count) => count is >= int.MinValue and <= int.MaxValue ? (int)count : null;
}
