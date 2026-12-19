// The guards every path inside a worktree goes through before a file call: a path recorded in the undo journal (an
// untrusted file outside the repo) or listed by git must stay inside the worktree and out of every `.git`, and no link
// may lead a read or a write elsewhere (on Windows to `\\host\share`, which sends the user's credentials to the host).
// Ported from UndoJournal.swift isSafePath (1168-1177) and safeFile (1182-1196) at fa39b0c, with the Windows rules
// added: both separators split a path (so a tampered `a\..\..\x` cannot pass), drive letters (`C:\`, drive-relative
// `C:foo`), UNC and device paths, NTFS alternate data streams (any colon), the reserved device names, a trailing dot or
// space (Windows drops them, so `.git.` is `.git`) and the 8.3 short name `GIT~1`. Folders and the leaf are checked
// without following links: a symlink or a junction (any reparse point that names another place) is refused.
// FirstLinkIn (a folder git deletes as a whole, such as a worktree to remove) is a Windows addition, ported for the
// worktree remove of GitOperations.swift at 888c259 (removeWorktree 1129-1150), which has no such guard. Where a forced
// write replaces an entry (IsBelowLink's leaf, and FirstLinkIn with allowTrueSymlinks), a true Windows symlink
// (IO_REPARSE_TAG_SYMLINK, IsWindowsSymlink) is fine: Git for Windows reports it as a symlink and removes the link
// itself; a junction, a mount point or any other reparse point is walked as a plain folder, so it is refused. A folder
// git deletes as a whole (a worktree to remove) stays strict: any link below it is refused, a true symlink too.
using System.Runtime.InteropServices;
using System.Security;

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

    /// <summary>The code points HFS+ ignores in names (git's <c>is_hfs_dotgit</c> drops them too).</summary>
    private static readonly (int First, int Last)[] Ignorable =
        [(0x200C, 0x200F), (0x202A, 0x202E), (0x206A, 0x206F), (0xFEFF, 0xFEFF)];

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
        var rules = flavor ?? PathFlavor.Host;
        if (relative.Length == 0 || relative.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        if (rules == PathFlavor.Windows && (rules.IsUncOrDevice(relative) || rules.IsAbsolute(relative)))
        {
            return false;
        }

        if (relative[0] == '/')
        {
            return false;
        }

        foreach (var part in Parts(relative, rules))
        {
            if (part.Length == 0 || part is "." or ".." || IsDotGit(part))
            {
                return false;
            }

            if (rules == PathFlavor.Windows && !IsSafeWindowsName(part))
            {
                return false;
            }
        }

        return true;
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
        if (!IsSafe(relative))
        {
            throw UndoError.UnsafePath(relative);
        }

        var parts = Parts(relative, PathFlavor.Host);
        var folder = cwd;
        for (var index = 0; index < parts.Length - 1; index++)
        {
            folder = Path.Combine(folder, parts[index]);
            switch (Lstat(folder))
            {
                case EntryKind.Directory:
                    continue;
                case EntryKind.Missing when create:
                    try
                    {
                        Directory.CreateDirectory(folder);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        throw UndoError.UnsafePath(relative);
                    }

                    continue;
                case EntryKind.Missing:
                    // Nothing under a missing folder: the rest cannot be a link either.
                    return Path.Combine(cwd, Path.Combine(parts));
                default:
                    throw UndoError.UnsafePath(relative);
            }
        }

        return Path.Combine(cwd, Path.Combine(parts));
    }

    /// <summary>
    /// Whether git could read or write outside the worktree through <paramref name="relative"/>, a path git is given
    /// (relative to <paramref name="cwd"/>): a folder of it (not its leaf) is a link, read without following any (a
    /// symlink, a junction or a mount point, which Git for Windows takes for a plain folder), or it is not a plain path,
    /// which git would fold before looking (a <c>..</c> or an empty component, a trailing separator aside; a rooted or
    /// drive-relative path; a colon on Windows). <c>.</c> components are skipped. The folders are walked from
    /// <paramref name="cwd"/> down; the walk stops at the first missing folder or file (git then finds no such path).
    /// <paramref name="folders"/> caches what each folder is across many paths. The session checks the files of a hunk
    /// or line apply with it too. <paramref name="leaf"/>: the leaf counts too when it is a folder link or an entry
    /// that cannot be read (<see cref="IsFolderLinkOrOther"/>), for a write that replaces whatever is at the path (a
    /// forced checkout of a file removes a folder there, and Git for Windows walks a junction as a plain folder); a
    /// file link, and on Windows a true symlink (<see cref="IsWindowsSymlink"/>), is fine (git removes the link itself).
    /// </summary>
    public static bool IsBelowLink(
        string cwd, string relative, Dictionary<string, EntryKind>? folders = null, bool leaf = false)
    {
        if (relative.Length == 0 || Path.IsPathRooted(relative)
            || (OperatingSystem.IsWindows() && relative.Contains(':', StringComparison.Ordinal)))
        {
            return true;
        }

        var parts = Parts(relative, PathFlavor.Host);
        // One trailing separator names a folder (`git status` lists an untracked one as `dir/`).
        var count = parts.Length > 1 && parts[^1].Length == 0 ? parts.Length - 1 : parts.Length;
        var kept = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            switch (parts[index])
            {
                case "..":
                case "" when index > 0:
                    return true;
                case "." or "":
                    continue;
                default:
                    kept.Add(parts[index]);
                    break;
            }
        }

        var folder = cwd;
        for (var index = 0; index < kept.Count - 1; index++)
        {
            folder = Path.Combine(folder, kept[index]);
            if (folders is null || !folders.TryGetValue(folder, out var kind))
            {
                kind = Lstat(folder);
                folders?.Add(folder, kind);
            }

            switch (kind)
            {
                case EntryKind.Directory:
                    continue;
                case EntryKind.Link or EntryKind.Other:
                    return true;
                default:
                    return false;
            }
        }

        return leaf && kept.Count > 0 && IsFolderLinkOrOther(Path.Combine(folder, kept[^1]));
    }

    /// <summary>Whether <paramref name="path"/> is a folder link (a junction, a folder symlink, a mount point: a
    /// <see cref="EntryKind.Link"/> with the directory attribute) or an entry that cannot be read
    /// (<see cref="EntryKind.Other"/>), read without following a link; an attribute read that fails counts (fail
    /// closed). On Windows a true symlink does not (<see cref="IsWindowsSymlink"/>: git removes the link itself); off
    /// Windows every folder symlink does.</summary>
    internal static bool IsFolderLinkOrOther(string path)
    {
        switch (Lstat(path))
        {
            case EntryKind.Other:
                return true;
            case EntryKind.Link when IsWindowsSymlink(path):
                return false;
            case EntryKind.Link:
                try
                {
                    return File.GetAttributes(path).HasFlag(FileAttributes.Directory);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                                  or NotSupportedException)
                {
                    return true;
                }

            default:
                return false;
        }
    }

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
    /// for a real folder at a file's path a forced write replaces.
    /// </summary>
    public static string? FirstLinkIn(string folder, bool allowTrueSymlinks = false)
    {
        switch (Lstat(folder))
        {
            case EntryKind.Missing:
                return null;
            case EntryKind.Directory:
                break;
            default:
                return folder;
        }

        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };
        var pending = new Stack<string>([folder]);
        while (pending.TryPop(out var current))
        {
            try
            {
                foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", options))
                {
                    if (!entry.Attributes.HasFlag(FileAttributes.Directory))
                    {
                        continue;
                    }

                    switch (Lstat(entry.FullName))
                    {
                        case EntryKind.Directory:
                            pending.Push(entry.FullName);
                            break;
                        case EntryKind.Missing:
                            // Gone meanwhile: nothing to follow.
                            break;
                        case EntryKind.Link when allowTrueSymlinks && IsWindowsSymlink(entry.FullName):
                            // A forced write: Git for Windows removes a true symlink as a link.
                            break;
                        default:
                            return entry.FullName;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
            {
                return current;
            }
        }

        return null;
    }

    /// <summary>
    /// What <paramref name="path"/> is, without following a link (its own attributes). A reparse point counts as a
    /// <see cref="EntryKind.Link"/> unless Histq.Platform's reader says it names no other place (a cloud file
    /// placeholder, a deduplicated file: <see cref="ReparseData.Target"/> null); unread, every reparse point is a link.
    /// </summary>
    internal static EntryKind Lstat(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return EntryKind.Missing;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            // PathTooLongException is an IOException: unreadable entries fail closed.
            return EntryKind.Other;
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint) && !IsPlainReparsePoint(path))
        {
            return EntryKind.Link;
        }

        if (attributes.HasFlag(FileAttributes.Directory))
        {
            return EntryKind.Directory;
        }

        return attributes.HasFlag(FileAttributes.Device) ? EntryKind.Other : EntryKind.File;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a true Windows symlink (reparse tag <c>IO_REPARSE_TAG_SYMLINK</c>), read
    /// without following it (<c>FindFirstFileW</c>: <c>dwReserved0</c> holds the tag of a reparse point). Git for
    /// Windows reports such a link as a symlink and removes the link itself, never what it points at; it walks a
    /// junction, a mount point or any other reparse point as a plain folder. False off Windows, and when the tag cannot
    /// be read (fail closed: the caller refuses the link).
    /// </summary>
    internal static bool IsWindowsSymlink(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var handle = FindFirstFileW(path, out var data);
        if (handle == -1 || handle == 0)
        {
            return false;
        }

        FindClose(handle);
        return ((FileAttributes)data.Attributes).HasFlag(FileAttributes.ReparsePoint)
            && data.Reserved0 == ReparseData.SymlinkTag;
    }

    /// <summary>The components of <paramref name="relative"/>, empty ones kept: split on <c>/</c>, and on <c>\</c> too
    /// by Windows rules.</summary>
    internal static string[] Parts(string relative, PathFlavor flavor) =>
        flavor == PathFlavor.Windows ? relative.Split(['/', '\\']) : relative.Split('/');

    /// <summary>A reparse point that names no other place, so the entry is read as it is (Windows only).</summary>
    private static bool IsPlainReparsePoint(string path) =>
        OperatingSystem.IsWindows() && WorkspaceDisk.WindowsReparseReader?.Invoke(path) is { } data
        && ReparseData.Target(data) is null;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstFileW(string fileName, out FindData data);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint handle);

    /// <summary>WIN32_FIND_DATAW (the three FILETIMEs as pairs of DWORDs, so no field is padded).</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindData
    {
        public uint Attributes;
        public uint CreationLow;
        public uint CreationHigh;
        public uint AccessLow;
        public uint AccessHigh;
        public uint WriteLow;
        public uint WriteHigh;
        public uint SizeHigh;
        public uint SizeLow;

        /// <summary>The reparse tag when <see cref="Attributes"/> has FILE_ATTRIBUTE_REPARSE_POINT.</summary>
        public uint Reserved0;
        public uint Reserved1;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string FileName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string AlternateFileName;
    }

    /// <summary><c>.git</c> in any case once the code points HFS+ ignores are dropped.</summary>
    private static bool IsDotGit(string part)
    {
        var visible = new System.Text.StringBuilder(part.Length);
        foreach (var rune in part.EnumerateRunes())
        {
            if (!Ignorable.Any(range => rune.Value >= range.First && rune.Value <= range.Last))
            {
                visible.Append(rune.ToString());
            }
        }

        return string.Equals(visible.ToString(), ".git", StringComparison.OrdinalIgnoreCase);
    }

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
