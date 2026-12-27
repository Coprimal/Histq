// Reads the stashes (each with the commit it was made on, where the graph attaches its row) and the worktrees of a
// repository. The Rust core (core/histq-core/src/read/refs.rs) runs git and parses its output; this makes the records of
// the result. git prints a worktree's path in its own form (`C:/Users/...` on Windows); it becomes a native path here.
using System.Globalization;
using PackedRange = Histq.Core.LogReader.PackedRange;

namespace Histq.Core;

/// <param name="Index"><c>n</c> of <c>stash@{n}</c>; 0 is the newest.</param>
/// <param name="Hash">The stash commit (<c>stash@{n}</c>).</param>
/// <param name="Base">The commit the stash was made on (<c>stash@{n}^1</c>).</param>
/// <param name="OtherParents">The index commit (<c>^2</c>) and, for <c>stash -u</c>/<c>-a</c>, the untracked files
/// commit (<c>^3</c>).</param>
/// <param name="Message">The reflog message, e.g. <c>On main: guide tweaks</c> or <c>WIP on main: &lt;subject&gt;</c>.</param>
public sealed record Stash(
    int Index, string Hash, string Base, IReadOnlyList<string> OtherParents, string Message, DateTimeOffset Date)
{
    public string Id => Hash;

    /// <summary>The ref selector for commands (<c>stash@{n}</c>).</summary>
    public string Selector => string.Create(CultureInfo.InvariantCulture, $"stash@{{{Index}}}");

    public bool Equals(Stash? other) =>
        other is not null
        && Index == other.Index
        && string.Equals(Hash, other.Hash, StringComparison.Ordinal)
        && string.Equals(Base, other.Base, StringComparison.Ordinal)
        && OtherParents.SequenceEqual(other.OtherParents, StringComparer.Ordinal)
        && string.Equals(Message, other.Message, StringComparison.Ordinal)
        && Date == other.Date;

    public override int GetHashCode() =>
        HashCode.Combine(Index, StringComparer.Ordinal.GetHashCode(Hash), OtherParents.Count, Date);
}

/// <param name="Path">The absolute path git reports, as a native path (backslashes on Windows).</param>
/// <param name="Head">The checked-out commit; null for a bare repository or an unborn branch.</param>
/// <param name="Branch">The full branch ref, e.g. <c>refs/heads/wt</c>; null when detached or bare.</param>
/// <param name="LockReason">The lock reason when locked (empty when no reason was given), null when not locked.</param>
/// <param name="PrunableReason">Why git could prune it (its folder is gone), null when it is fine.</param>
/// <param name="IsMain">The main worktree (git lists it first).</param>
public sealed record Worktree(
    string Path,
    string? Head,
    string? Branch,
    bool IsDetached,
    bool IsBare,
    string? LockReason,
    string? PrunableReason,
    bool IsMain)
{
    public bool IsLocked => LockReason is not null;

    public bool IsPrunable => PrunableReason is not null;
}

public static class StashWorktreeReader
{
    public static IReadOnlyList<string> WorktreeArguments { get; } = ["worktree", "list", "--porcelain", "-z"];

    /// <summary>
    /// The stashes, newest first. <paramref name="env"/> must be the read environment built by
    /// <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws <see cref="GitError"/>.
    /// </summary>
    public static Task<IReadOnlyList<Stash>> StashesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        CoreReads.RunAsync("stashes.read", git => new { git }, UnpackStashes, runner, cwd, env, ct);

    /// <summary>
    /// The worktrees, the main one first; those whose path is a network, device or relative one are left out and
    /// counted (<see cref="WorktreeList.Refused"/>). <paramref name="env"/> must be the read environment built by
    /// <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws <see cref="GitError"/>.
    /// </summary>
    public static Task<WorktreeList> WorktreesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        CoreReads.RunAsync(
            "worktrees.read", git => new { git, refuse = Refuse(PathFlavor.Host) },
            reply => UnpackWorktrees(reply, PathFlavor.Host), runner, cwd, env, ct);

    private static IReadOnlyList<Stash> UnpackStashes(CoreView reply)
    {
        const int headerSize = 8;
        const int stashSize = 40;
        const int rangeSize = 8;
        var stashes = new Stash[reply.Read<int>(0)];
        for (var i = 0; i < stashes.Length; i++)
        {
            var stash = reply.Read<PackedStash>(headerSize + (i * stashSize));
            string[] others = stash.OtherParents.Count == 0 ? [] : new string[stash.OtherParents.Count];
            for (var other = 0; other < others.Length; other++)
            {
                others[other] = reply.Text(reply.Read<PackedRange>(stash.OtherParents.Start + (other * rangeSize)));
            }

            stashes[i] = new Stash(
                i, reply.Text(stash.Hash), reply.Text(stash.Base), others, reply.Text(stash.Message),
                ReadParsing.UnixDate(stash.Time));
        }

        return stashes;
    }

    /// <summary>A stash of <c>STASHES</c> of histq_core.h.</summary>
    private readonly record struct PackedStash(
        long Time, PackedRange Hash, PackedRange Base, PackedRange Message, PackedRange OtherParents);

    /// <summary>The worktrees of an output of <see cref="WorktreeArguments"/>. <paramref name="flavor"/>'s path rules
    /// decide which paths are refused (<see cref="IsRefusedPath"/>).</summary>
    internal static WorktreeList ParseWorktrees(ReadOnlySpan<byte> output, PathFlavor flavor) =>
        NativeCore.Call(
            CoreMessage.Request("worktrees.parse", new { refuse = Refuse(flavor) }).Json, output,
            reply => UnpackWorktrees(reply, flavor));

    /// <summary>The <c>REFUSE</c> of histq_core.h.</summary>
    private static string Refuse(PathFlavor flavor) => flavor == PathFlavor.Windows ? "windows" : "posix";

    /// <summary>The core has refused paths as git printed them. Here each one is checked again, and as the native path
    /// that Histq would open. git lists the main worktree first; when that is refused, on either side, no other one is
    /// the main one.</summary>
    private static WorktreeList UnpackWorktrees(CoreView reply, PathFlavor flavor)
    {
        const int headerSize = 8;
        const int worktreeSize = 44;
        var count = reply.Read<int>(0);
        var refused = reply.Read<int>(4);
        var worktrees = new List<Worktree>(count);
        for (var i = 0; i < count; i++)
        {
            var worktree = reply.Read<PackedWorktree>(headerSize + (i * worktreeSize));
            var path = reply.Text(worktree.Path);
            if (IsRefusedPath(path, flavor))
            {
                refused++;
                continue;
            }

            worktrees.Add(new Worktree(
                NativePath(path), reply.TextOrNull(worktree.Head), reply.TextOrNull(worktree.Branch),
                IsDetached: (worktree.Flags & 1) != 0, IsBare: (worktree.Flags & 2) != 0,
                reply.TextOrNull(worktree.LockReason), reply.TextOrNull(worktree.PrunableReason),
                IsMain: (worktree.Flags & 4) != 0));
        }

        return new WorktreeList(worktrees, refused);
    }

    /// <summary>A worktree of <c>WORKTREES</c> of histq_core.h.</summary>
    private readonly record struct PackedWorktree(
        PackedRange Path, PackedRange Head, PackedRange Branch, PackedRange LockReason, PackedRange PrunableReason,
        uint Flags);

    /// <summary>
    /// A worktree path git printed (<paramref name="path"/>, raw) that Histq never opens: a UNC or device path, or a
    /// relative one (checked on the raw path, before <see cref="NativePath"/> would make it absolute against the
    /// process's folder), and again on the native path. Only strings: nothing is probed on disk.
    /// </summary>
    public static bool IsRefusedPath(string path, PathFlavor flavor)
    {
        if (path.Length == 0 || flavor.IsUncOrDevice(path) || !flavor.IsAbsolute(path))
        {
            return true;
        }

        var native = NativePath(path);
        return flavor.IsUncOrDevice(native) || !flavor.IsAbsolute(native);
    }

    /// <summary>
    /// <paramref name="path"/> as git printed it, made native: on Windows <see cref="System.IO.Path.GetFullPath(string)"/>
    /// (<c>C:/Users/x</c> becomes <c>C:\Users\x</c>); unchanged elsewhere, and unchanged when it is empty or cannot be
    /// made a full path.
    /// </summary>
    internal static string NativePath(string path)
    {
        if (!OperatingSystem.IsWindows() || path.Length == 0)
        {
            return path;
        }

        try
        {
            return System.IO.Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException
                                          or IOException or System.Security.SecurityException)
        {
            return path;
        }
    }
}

/// <summary>The worktrees git lists that Histq may open, the main one first, and how many it left out
/// (<see cref="StashWorktreeReader.IsRefusedPath"/>: a network, device or relative path).</summary>
public sealed class WorktreeList(IReadOnlyList<Worktree> worktrees, int refused) : IReadOnlyList<Worktree>
{
    /// <summary>The worktrees git listed with a path Histq refuses (left out of the list).</summary>
    public int Refused => refused;

    public int Count => worktrees.Count;

    public Worktree this[int index] => worktrees[index];

    public IEnumerator<Worktree> GetEnumerator() => worktrees.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
