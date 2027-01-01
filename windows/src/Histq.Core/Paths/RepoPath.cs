// The guards every path inside a worktree goes through before a file call: a path recorded in the undo journal (an
// untrusted file outside the repo) or listed by git must stay inside the worktree and out of every `.git`, and no link
// may lead a read or a write elsewhere (on Windows to `\\host\share`, which sends the user's credentials to the host).
// The checks are the core's (the "paths." calls of histq_core.h), and this file asks it. A path with half a character
// (a name of Windows can hold one, JSON cannot) is refused here.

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
    /// The full path of <paramref name="relative"/> under <paramref name="cwd"/> for a read: an
    /// <see cref="IsSafe"/> path whose folders are checked from the worktree down without following links (each one a
    /// real folder, or missing, which only means the file is not there) and whose leaf is not a link, so a journal file
    /// or a planted link cannot send the read elsewhere. Nothing is created. Throws <see cref="UndoError"/>
    /// (<see cref="UndoErrorKind.UnsafePath"/>) otherwise.
    /// </summary>
    public static string SafeFileForRead(string cwd, string relative)
    {
        var full = CheckedFolders(cwd, relative);
        return Lstat(full) == EntryKind.Link ? throw UndoError.UnsafePath(relative) : full;
    }

    /// <summary>
    /// The full path of <paramref name="relative"/> under <paramref name="cwd"/> with its folders checked as
    /// <see cref="SafeFileForRead"/> does, its leaf left to the caller (a recorded symlink is read or removed as a link,
    /// never followed).
    /// </summary>
    internal static string CheckedFolders(string cwd, string relative)
    {
        if (!IsText(cwd) || !IsText(relative))
        {
            throw UndoError.UnsafePath(relative);
        }

        var request = CoreMessage.Request(
            "paths.checked_folders", new { cwd, path = relative, create = false, rules = Rules(PathFlavor.Host) });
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
    /// For many paths ask <see cref="AreBelowLink"/>.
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
}
