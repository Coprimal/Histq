// The guards every path inside a worktree goes through before a file call: a path recorded in the undo journal (an
// untrusted file outside the repo) or listed by git must stay inside the worktree and out of every `.git`, and no link
// may lead a read or a write elsewhere (on Windows to `\\host\share`, which sends the user's credentials to the host).
// Ported from UndoJournal.swift isSafePath (1168-1177) and safeFile (1182-1196) at fa39b0c, with the Windows rules
// added: both separators split a path (so a tampered `a\..\..\x` cannot pass), drive letters (`C:\`, drive-relative
// `C:foo`), UNC and device paths, NTFS alternate data streams (any colon), the reserved device names, a trailing dot or
// space (Windows drops them, so `.git.` is `.git`) and the 8.3 short name `GIT~1`. Folders and the leaf are checked
// without following links: a symlink or a junction (any reparse point that names another place) is refused.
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
    /// or line apply with it too.
    /// </summary>
    public static bool IsBelowLink(string cwd, string relative, Dictionary<string, EntryKind>? folders = null)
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

        return false;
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

    /// <summary>The components of <paramref name="relative"/>, empty ones kept: split on <c>/</c>, and on <c>\</c> too
    /// by Windows rules.</summary>
    internal static string[] Parts(string relative, PathFlavor flavor) =>
        flavor == PathFlavor.Windows ? relative.Split(['/', '\\']) : relative.Split('/');

    /// <summary>A reparse point that names no other place, so the entry is read as it is (Windows only).</summary>
    private static bool IsPlainReparsePoint(string path) =>
        OperatingSystem.IsWindows() && WorkspaceDisk.WindowsReparseReader?.Invoke(path) is { } data
        && ReparseData.Target(data) is null;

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
    private static bool IsSafeWindowsName(string part)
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
