// The guards every path inside a worktree goes through before a file call: a path recorded in the undo journal (an
// untrusted file outside the repo) or listed by git must stay inside the worktree and out of every `.git`, and no link
// may lead a read or a write elsewhere (on Windows to `\\host\share`, which sends the user's credentials to the host).
// The checks are the core's (the "paths." calls of histq_core.h), and this file asks it. A path with half a character
// (a name of Windows can hold one, JSON cannot) is refused here. Git's listings are read here.

namespace Histq.Core;

public static class RepoPath
{
    /// <summary>What an entry on disk is, read without following a link (lstat).</summary>
    public enum EntryKind
    {
        Missing,
        File,
        Directory,

        /// <summary>A symlink, a junction or another reparse point that names a place (a dangling one too).</summary>
        Link,

        /// <summary>Anything else (a device, a socket), or an entry that cannot be read.</summary>
        Other,
    }

    /// <summary>Windows device names, reserved with any extension and in any case (<c>con.txt</c>, <c>Aux</c>).</summary>
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    /// <summary>
    /// Whether <paramref name="relative"/> stays inside the worktree and out of every repository's <c>.git</c> (a nested
    /// one too), by <paramref name="flavor"/>'s rules (the host's by default). Both: not empty, no NUL, not absolute, no
    /// empty, <c>.</c> or <c>..</c> component, no component that names <c>.git</c> in any case (or with the code points
    /// HFS+ ignores). Windows also splits on <c>\</c> and refuses a UNC or device path, any colon (a drive, a
    /// drive-relative <c>C:foo</c>, an alternate data stream), a reserved device name with or without an extension, a
    /// component ending in a dot or a space, the short name <c>GIT~n</c>, and the characters NTFS forbids.
    /// </summary>
    public static bool IsSafe(string relative, PathFlavor? flavor = null)
    {
        if (!IsText(relative))
        {
            return false;
        }

        var request = CoreMessage.Request("paths.safe", new { path = relative, rules = Rules(flavor ?? PathFlavor.Host) });
        return NativeCore.Call(request, reply => reply.Decode<SafeReply>()).Safe;
    }

    /// <summary>Whether <paramref name="path"/> exists and is a link (a symlink, a junction or another reparse point),
    /// read without following it: a folder that is one is never recursed into or replaced.</summary>
    public static bool IsLinkEntry(string path) => Lstat(path) == EntryKind.Link;

    /// <summary>
    /// The full path of <paramref name="relative"/> under <paramref name="cwd"/> for a write: an
    /// <see cref="IsSafe"/> path whose folders are checked from the worktree down without following links (each one
    /// a real folder, made when missing) and whose leaf is not a link, so a journal file or a planted link cannot send
    /// the write elsewhere. Throws <see cref="UndoError"/> (<see cref="UndoErrorKind.UnsafePath"/>) otherwise.
    /// </summary>
    public static string SafeFileForWrite(string cwd, string relative)
    {
        var full = CheckedFolders(cwd, relative, create: true);
        return Lstat(full) == EntryKind.Link ? throw UndoError.UnsafePath(relative) : full;
    }

    /// <summary>
    /// The full path of <paramref name="relative"/> under <paramref name="cwd"/> for a read: as
    /// <see cref="SafeFileForWrite"/>, but nothing is created (a missing folder only means the file is not there).
    /// </summary>
    public static string SafeFileForRead(string cwd, string relative)
    {
        var full = CheckedFolders(cwd, relative, create: false);
        return Lstat(full) == EntryKind.Link ? throw UndoError.UnsafePath(relative) : full;
    }

    /// <summary>
    /// The full path of <paramref name="relative"/> under <paramref name="cwd"/> with its folders checked as
    /// <see cref="SafeFileForWrite"/> does (made when <paramref name="create"/>), its leaf left to the caller (a
    /// recorded symlink is read or removed as a link, never followed).
    /// </summary>
    internal static string CheckedFolders(string cwd, string relative, bool create)
    {
        if (!IsText(cwd) || !IsText(relative))
        {
            throw UndoError.UnsafePath(relative);
        }

        var request = CoreMessage.Request(
            "paths.checked_folders", new { cwd, path = relative, create, rules = Rules(PathFlavor.Host) });
        try
        {
            return NativeCore.Call(request, reply => reply.Decode<FolderReply>()).Path;
        }
        catch (CoreException error) when (error.Kind == "unsafe_path")
        {
            throw UndoError.UnsafePath(relative);
        }
    }

    /// <summary>
    /// Whether git could read or write outside the worktree through <paramref name="relative"/>, a path git is given
    /// (relative to <paramref name="cwd"/>): a folder of it (not its leaf) is a link, read without following any (a
    /// symlink, a junction or a mount point, which Git for Windows takes for a plain folder), or it is not a plain path,
    /// which git would fold before looking (a <c>..</c> or an empty component, a trailing separator aside; a rooted or
    /// drive-relative path; a colon on Windows). <c>.</c> components are skipped. The folders are walked from
    /// <paramref name="cwd"/> down; the walk stops at the first missing folder or file (git then finds no such path).
    /// For many paths ask <see cref="AreBelowLink"/>. The session checks the files of a hunk or line apply with it too.
    /// <paramref name="leaf"/>: the leaf counts too when it is a folder link or an entry that cannot be read, for a
    /// write that replaces whatever is at the path (a forced checkout of a file removes a folder there, and Git for
    /// Windows walks a junction as a plain folder); a file link, and on Windows a true symlink
    /// (<see cref="IsWindowsSymlink"/>), is fine (git removes the link itself).
    /// </summary>
    public static bool IsBelowLink(string cwd, string relative, bool leaf = false) =>
        AreBelowLink(cwd, [relative], leaf)[0];

    /// <summary><see cref="IsBelowLink"/> for each of <paramref name="paths"/>, in their order; each folder is read
    /// once.</summary>
    public static IReadOnlyList<bool> AreBelowLink(string cwd, IReadOnlyList<string> paths, bool leaf = false)
    {
        if (paths.Count == 0 || !IsText(cwd))
        {
            return [.. paths.Select(_ => true)];
        }

        // An empty path is one below a link.
        var asked = paths.Select(path => IsText(path) ? path : "");
        var request = CoreMessage.Request(
            "paths.below_link", new { cwd, paths = asked, leaf, rules = Rules(PathFlavor.Host) });
        var below = NativeCore.Call(request, reply => reply.Decode<BelowReply>()).BelowLink;
        // Not one answer for each path: none can be told.
        return below.Count == paths.Count ? below : [.. paths.Select(_ => true)];
    }

    /// <summary>The first of <paramref name="paths"/> that <see cref="IsBelowLink"/> (its leaf aside); null without
    /// one.</summary>
    internal static string? FirstBelowLink(string cwd, IReadOnlyList<string> paths) =>
        paths.Zip(AreBelowLink(cwd, paths)).FirstOrDefault(path => path.Second).First;

    /// <summary>
    /// The paths of a NUL-separated git listing (<c>-z</c>: raw bytes, never quoted), empty fields dropped, each with
    /// its first <paramref name="skip"/> bytes dropped (a status record's <c>XY </c>; a field no longer than that is
    /// dropped). Decoded strictly: Git for Windows writes a name that is not UTF-8 under another name than a lossy
    /// decode gives (0x80-0x9F as two hex digits, 0xA0-0xFF as U+00A0-U+00FF), so a link guard would read the wrong
    /// entry; such a path throws <see cref="GitOperationErrorKind.UnreadablePath"/> (<see cref="DecodeListed"/>).
    /// </summary>
    internal static List<string> ListedPaths(ReadOnlySpan<byte> listing, int skip = 0)
    {
        var paths = new List<string>();
        while (listing.Length > 0)
        {
            var end = listing.IndexOf((byte)0);
            var field = end < 0 ? listing : listing[..end];
            listing = end < 0 ? [] : listing[(end + 1)..];
            if (field.Length > skip)
            {
                paths.Add(DecodeListed(field[skip..]));
            }
        }

        return paths;
    }

    /// <summary>
    /// The mode and path of each record of a NUL-separated git listing whose records are <c>&lt;mode&gt; SP ... TAB
    /// &lt;path&gt;</c> (<c>ls-tree -r -z</c>: <c>&lt;mode&gt; SP &lt;type&gt; SP &lt;oid&gt; TAB &lt;path&gt;</c>;
    /// <c>ls-files -s -z</c>: <c>&lt;mode&gt; SP &lt;oid&gt; SP &lt;stage&gt; TAB &lt;path&gt;</c>): the mode is the text
    /// before the first space, the path everything after the first tab (a path may hold a tab), decoded strictly
    /// (<see cref="DecodeListed"/>). Empty records are dropped; a record without a space before its first tab throws
    /// <see cref="GitError"/> (fail closed: a guard must not skip what it cannot read).
    /// </summary>
    internal static List<(string Mode, string Path)> ListedEntries(ReadOnlySpan<byte> listing)
    {
        var entries = new List<(string Mode, string Path)>();
        while (listing.Length > 0)
        {
            var end = listing.IndexOf((byte)0);
            var record = end < 0 ? listing : listing[..end];
            listing = end < 0 ? [] : listing[(end + 1)..];
            if (record.Length == 0)
            {
                continue;
            }

            var tab = record.IndexOf((byte)'\t');
            var space = tab < 0 ? -1 : record[..tab].IndexOf((byte)' ');
            if (space <= 0)
            {
                throw GitError.Other(0, "a git listing Histq cannot read");
            }

            entries.Add((System.Text.Encoding.ASCII.GetString(record[..space]), DecodeListed(record[(tab + 1)..])));
        }

        return entries;
    }

    /// <summary><paramref name="path"/> (a path git listed, raw bytes) as text when it is valid UTF-8; else throws
    /// <see cref="GitOperationErrorKind.UnreadablePath"/> with the path quoted as git quotes it (<see cref="Escaped"/>),
    /// so a guard never checks another name than the one git writes.</summary>
    internal static string DecodeListed(ReadOnlySpan<byte> path) =>
        GitInvocation.DecodeUTF8(path) ?? throw new GitOperationError(GitOperationErrorKind.UnreadablePath, Escaped(path));

    /// <summary><paramref name="bytes"/> with printable ASCII kept, a backslash doubled and every other byte as
    /// <c>\ooo</c> (octal, as git quotes a path: <c>x\206/y</c>).</summary>
    internal static string Escaped(ReadOnlySpan<byte> bytes)
    {
        var text = new System.Text.StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (b == (byte)'\\')
            {
                text.Append(@"\\");
            }
            else if (b is >= 0x20 and < 0x7F)
            {
                text.Append((char)b);
            }
            else
            {
                text.Append('\\').Append(Convert.ToString(b, 8).PadLeft(3, '0'));
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// The first folder link git could follow out of <paramref name="folder"/> before it deletes or overwrites the
    /// files there (Git for Windows takes a junction for a plain folder: <c>git worktree remove</c> deleted the files
    /// it points at): <paramref name="folder"/> itself when it is a link or not a folder, else the full path of the
    /// first folder link (a junction, a folder symlink, a mount point) anywhere below it, hidden and system folders
    /// too; null when there is none or <paramref name="folder"/> is missing. Every real folder below is walked, read
    /// without following any link; a file link (git removes the link itself) and a reparse point that names no other
    /// place (<see cref="Lstat"/>) are fine. <paramref name="allowTrueSymlinks"/>: on Windows a true symlink below
    /// <paramref name="folder"/> is fine too (<see cref="IsWindowsSymlink"/>: Git for Windows removes the link, not
    /// what it points at; <paramref name="folder"/> itself is refused whatever link it is), only for a real folder at a
    /// file's path a forced write replaces; a worktree remove leaves it false (any folder link refused). A folder that
    /// cannot be read is returned (fail closed). Used before a worktree remove, by the submodule remove and update, and
    /// for a real folder at a file's path a forced write replaces. Not on the UI thread: it waits for the walk.
    /// </summary>
    public static string? FirstLinkIn(string folder, bool allowTrueSymlinks = false)
    {
        if (!IsText(folder))
        {
            return folder;
        }

        var request = CoreMessage.Request("paths.first_link_in", new { folder, allowTrueSymlinks });
        return NativeCore.RunAsync(request, reply => reply.Decode<LinkReply>().Link).GetAwaiter().GetResult();
    }

    /// <summary>
    /// What <paramref name="path"/> is, without following a link (its own attributes). A reparse point counts as a
    /// <see cref="EntryKind.Link"/> unless it names no other place (a cloud file placeholder, a deduplicated file:
    /// <see cref="ReparseData.Target"/> null); unread, every reparse point is a link.
    /// </summary>
    internal static EntryKind Lstat(string path) => Kind(path).Kind switch
    {
        "missing" => EntryKind.Missing,
        "file" => EntryKind.File,
        "folder" => EntryKind.Directory,
        "link" => EntryKind.Link,
        _ => EntryKind.Other,
    };

    /// <summary>
    /// Whether <paramref name="path"/> is a true Windows symlink (reparse tag <c>IO_REPARSE_TAG_SYMLINK</c>), read
    /// without following it. Git for Windows reports such a link as a symlink and removes the link itself, never what it
    /// points at; it walks a junction, a mount point or any other reparse point as a plain folder. False off Windows, and
    /// when the tag cannot be read (fail closed: the caller refuses the link).
    /// </summary>
    internal static bool IsWindowsSymlink(string path) => Kind(path).IsWindowsSymlink;

    private static KindReply Kind(string path) =>
        IsText(path)
            ? NativeCore.Call(CoreMessage.Request("paths.kind", new { path }), reply => reply.Decode<KindReply>())
            : new KindReply("other");

    /// <summary>Whether JSON can hold <paramref name="path"/>: no half of a character stands alone in it.</summary>
    internal static bool IsText(string path)
    {
        for (var index = 0; index < path.Length; index++)
        {
            if (char.IsSurrogate(path[index]) && !char.IsSurrogatePair(path, index++))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The core's name of <paramref name="flavor"/>.</summary>
    internal static string Rules(PathFlavor flavor) => flavor == PathFlavor.Windows ? "windows" : "posix";

    private sealed record KindReply(string Kind, bool IsWindowsSymlink = false);

    private sealed record SafeReply(bool Safe);

    private sealed record BelowReply(IReadOnlyList<bool> BelowLink);

    private sealed record FolderReply(string Path);

    private sealed record LinkReply(string? Link);

    /// <summary>The components of <paramref name="relative"/>, empty ones kept: split on <c>/</c>, and on <c>\</c> too
    /// by Windows rules.</summary>
    internal static string[] Parts(string relative, PathFlavor flavor) =>
        flavor == PathFlavor.Windows ? relative.Split(['/', '\\']) : relative.Split('/');

    /// <summary>One component by the Windows rules: no colon, no character NTFS forbids, no trailing dot or space, not
    /// a reserved device name (the part before the first dot, its trailing spaces dropped), not <c>GIT~n</c>.</summary>
    internal static bool IsSafeWindowsName(string part)
    {
        foreach (var c in part)
        {
            if (c < 0x20 || c is ':' or '<' or '>' or '"' or '|' or '?' or '*')
            {
                return false;
            }
        }

        if (part[^1] is '.' or ' ')
        {
            return false;
        }

        var dot = part.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ');
        if (ReservedNames.Contains(stem))
        {
            return false;
        }

        // The 8.3 short name Windows may give `.git` (GIT~1, or GIT~2 and up after a clash).
        return !(part.Length > 4 && part.StartsWith("git~", StringComparison.OrdinalIgnoreCase)
            && part[4..].All(char.IsAsciiDigit));
    }
}
