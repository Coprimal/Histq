// Reads the stashes (each with the commit it was made on, where the graph attaches its row) and the worktrees of a
// repository. git prints a worktree's path in its own form (`C:/Users/...` on Windows); it becomes a native path here.
using System.Globalization;
using System.Text;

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
    /// <summary><c>stash list</c> walks the <c>refs/stash</c> reflog (and handles a repo without stashes). The message
    /// comes last: reflog messages are single-line.</summary>
    public static IReadOnlyList<string> StashArguments { get; } = ["stash", "list", "--format=%H%x1f%P%x1f%ct%x1f%gs"];

    public static IReadOnlyList<string> WorktreeArguments { get; } = ["worktree", "list", "--porcelain", "-z"];

    /// <summary>
    /// The stashes, newest first. <paramref name="env"/> must be the read environment built by
    /// <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws <see cref="GitError"/>.
    /// </summary>
    public static async Task<IReadOnlyList<Stash>> StashesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        ParseStashes((await runner.RunAsync(StashArguments, cwd, env, ct: ct).ConfigureAwait(false)).Text);

    /// <summary>
    /// The worktrees, the main one first; those whose path is a network, device or relative one are left out and
    /// counted (<see cref="WorktreeList.Refused"/>). <paramref name="env"/> must be the read environment built by
    /// <see cref="GitInvocation.ReadEnvironmentAsync"/> for this <paramref name="cwd"/>. Throws <see cref="GitError"/>.
    /// </summary>
    public static async Task<WorktreeList> WorktreesAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        ParseWorktrees(
            (await runner.RunAsync(WorktreeArguments, cwd, env, ct: ct).ConfigureAwait(false)).Stdout, PathFlavor.Host);

    internal static IReadOnlyList<Stash> ParseStashes(string output)
    {
        var stashes = new List<Stash>();
        foreach (var line in ReadParsing.SplitText(output, '\n'))
        {
            var fields = ReadParsing.SplitText(line, '\u001F', maxSplits: 3, omitEmpty: false);
            if (fields.Count != 4 || !LogParser.IsHash(fields[0]))
            {
                continue;
            }

            var parents = ReadParsing.SplitText(fields[1], ' ');
            if (parents.Count == 0)
            {
                continue;
            }

            var date = ReadParsing.UnixDate(ReadParsing.Seconds(fields[2]) ?? 0);
            stashes.Add(new Stash(stashes.Count, fields[0], parents[0], parents[1..], fields[3], date));
        }

        return stashes;
    }

    /// <summary>Each attribute ends with NUL and an empty attribute ends a worktree. git lists the main worktree first:
    /// only the first entry is the main one, also when it is refused. <paramref name="flavor"/>'s path rules decide
    /// which paths are refused (<see cref="IsRefusedPath"/>).</summary>
    internal static WorktreeList ParseWorktrees(ReadOnlySpan<byte> output, PathFlavor flavor)
    {
        var worktrees = new List<Worktree>();
        var attributes = new List<byte[]>();
        var entries = 0;
        var refused = 0;

        void Make()
        {
            var worktree = MakeWorktree(attributes, isMain: entries == 0, flavor, out var isRefused);
            if (worktree is not null)
            {
                worktrees.Add(worktree);
            }

            if (worktree is not null || isRefused)
            {
                entries++;
            }

            if (isRefused)
            {
                refused++;
            }

            attributes.Clear();
        }

        foreach (var range in ReadParsing.Split(output, (byte)0, omitEmpty: false))
        {
            var field = output[range];
            if (field.IsEmpty)
            {
                Make();
            }
            else
            {
                attributes.Add(field.ToArray());
            }
        }

        Make();
        return new WorktreeList(worktrees, refused);
    }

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

    /// <summary>An attribute is <c>&lt;key&gt;</c> or <c>&lt;key&gt; &lt;value&gt;</c>, split as bytes so a value keeps
    /// every character. A worktree whose path <see cref="IsRefusedPath"/> refuses is not made (null, with
    /// <paramref name="refused"/> set).</summary>
    private static Worktree? MakeWorktree(List<byte[]> attributes, bool isMain, PathFlavor flavor, out bool refused)
    {
        string? path = null;
        string? head = null;
        string? branch = null;
        var detached = false;
        var bare = false;
        string? lockReason = null;
        string? prunableReason = null;
        foreach (var attribute in attributes)
        {
            ReadOnlySpan<byte> bytes = attribute;
            var parts = ReadParsing.Split(bytes, (byte)' ', maxSplits: 1, omitEmpty: false);
            var key = Encoding.UTF8.GetString(bytes[parts[0]]);
            var value = parts.Count > 1 ? Encoding.UTF8.GetString(bytes[parts[1]]) : "";
            switch (key)
            {
                case "worktree":
                    path = value;
                    break;
                case "HEAD":
                    head = value.All(c => c == '0') ? null : value;
                    break;
                case "branch":
                    branch = value;
                    break;
                case "detached":
                    detached = true;
                    break;
                case "bare":
                    bare = true;
                    break;
                case "locked":
                    lockReason = value;
                    break;
                case "prunable":
                    prunableReason = value;
                    break;
            }
        }

        refused = path is not null && IsRefusedPath(path, flavor);
        return path is null || refused
            ? null
            : new Worktree(NativePath(path), head, branch, detached, bare, lockReason, prunableReason, isMain);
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
