// The file editor's codec and open gate: `EditableText` turns a working-tree file's bytes into the text that is edited
// and back, byte exact when unedited (strict UTF-8, BOM kept aside, CRLF files edited as LF), and `EditableFile.Read`
// opens a worktree path for editing without creating or following anything, refusing links (a symlink or a junction,
// the file's own or a parent folder's below the worktree), special files, big, binary and non-UTF-8 files with a typed
// `EditableFileRefusal`, and `EditableFile.Write` saves edited text back through the same checks (temp file, then
// replace). Ported from EditableFile.swift and RepoSession+Editor.swift writeEditedFile at 52c12c9; `EndingsKeepable`
// is Windows only (RichEditBox stores every line break as CR).
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Histq.Core;

/// <summary>How line breaks are written back.</summary>
public enum EditableLineEnding
{
    /// <summary>Every line break of the file is CRLF (and there is at least one): edited as LF, written as CRLF.</summary>
    Crlf,

    /// <summary>Anything else (LF, mixed, lone CR, no line break at all): the text is edited and written as is.</summary>
    Verbatim,
}

/// <summary>How a file's bytes are edited as text and written back.</summary>
public sealed class EditableText
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>Strict: invalid bytes throw, never decoded lossily.</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private EditableText(string text, bool hasBom, EditableLineEnding lineEnding)
    {
        Text = text;
        HasBom = hasBom;
        LineEnding = lineEnding;
    }

    /// <summary>The text to edit: the decoded bytes without the BOM, with CRLF turned into LF for
    /// <see cref="EditableLineEnding.Crlf"/>.</summary>
    public string Text { get; }

    /// <summary>The file starts with a UTF-8 BOM, which <see cref="Encode"/> writes back exactly once.</summary>
    public bool HasBom { get; }

    public EditableLineEnding LineEnding { get; }

    /// <summary>The bytes as editable text, or null when they are not valid UTF-8 (never decoded lossily).</summary>
    public static EditableText? Decode(ReadOnlySpan<byte> data)
    {
        var hasBom = data.StartsWith(Bom);
        var bytes = hasBom ? data[Bom.Length..] : data;
        var lineEnding = LineEndingOf(bytes);
        // In a CRLF file every CR is followed by an LF, so dropping every CR turns CRLF into LF.
        byte[]? withoutCr = null;
        if (lineEnding == EditableLineEnding.Crlf)
        {
            withoutCr = new byte[bytes.Length - bytes.Count((byte)0x0D)];
            var length = 0;
            foreach (var b in bytes)
            {
                if (b != 0x0D)
                {
                    withoutCr[length++] = b;
                }
            }
        }

        try
        {
            var text = withoutCr is null ? StrictUtf8.GetString(bytes) : StrictUtf8.GetString(withoutCr);
            return new EditableText(text, hasBom, lineEnding);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// The bytes to write for <paramref name="text"/>: a U+FEFF left at its start is dropped, the BOM put back when the
    /// file had one, and for <see cref="EditableLineEnding.Crlf"/> every line break written as CRLF (a pasted CRLF first
    /// turned into LF, so it never doubles). A lone surrogate (never in decoded text) is written as U+FFFD.
    /// </summary>
    public byte[] Encode(string text)
    {
        var body = text.Length > 0 && text[0] == '\uFEFF' ? text.AsSpan(1) : text.AsSpan();
        var utf8 = new byte[Encoding.UTF8.GetByteCount(body)];
        Encoding.UTF8.GetBytes(body, utf8);
        using var output = new MemoryStream(utf8.Length + (HasBom ? Bom.Length : 0));
        if (HasBom)
        {
            output.Write(Bom);
        }

        if (LineEnding == EditableLineEnding.Verbatim)
        {
            output.Write(utf8);
            return output.ToArray();
        }

        for (var index = 0; index < utf8.Length; index++)
        {
            var b = utf8[index];
            if (b == 0x0D && index + 1 < utf8.Length && utf8[index + 1] == 0x0A)
            {
                // CRLF → LF; the LF then writes CRLF.
            }
            else if (b == 0x0A)
            {
                output.WriteByte(0x0D);
                output.WriteByte(0x0A);
            }
            else
            {
                output.WriteByte(b);
            }
        }

        return output.ToArray();
    }

    /// <summary>
    /// Whether an editor that keeps only one kind of line break (RichEditBox stores each as CR) can give
    /// <paramref name="data"/>'s breaks back: false for mixed LF and CRLF, a lone CR, U+2028, U+0085, VT (0x0B) or FF
    /// (0x0C); true otherwise. Byte matches are exact on valid UTF-8 (0xC2 and 0xE2 only ever lead a sequence).
    /// </summary>
    public static bool EndingsKeepable(ReadOnlySpan<byte> data)
    {
        var crlf = false;
        var lf = false;
        for (var index = 0; index < data.Length; index++)
        {
            switch (data[index])
            {
                case 0x0D when index + 1 < data.Length && data[index + 1] == 0x0A:
                    crlf = true;
                    index++;
                    break;
                case 0x0D or 0x0B or 0x0C:
                    return false;
                case 0x0A:
                    lf = true;
                    break;
                case 0xC2 when index + 1 < data.Length && data[index + 1] == 0x85:
                    return false;
                case 0xE2 when index + 2 < data.Length && data[index + 1] == 0x80 && data[index + 2] == 0xA8:
                    return false;
            }
        }

        return !(crlf && lf);
    }

    /// <summary><see cref="EditableLineEnding.Crlf"/> when there is at least one CRLF, no lone LF and no lone CR; else
    /// <see cref="EditableLineEnding.Verbatim"/>.</summary>
    internal static EditableLineEnding LineEndingOf(ReadOnlySpan<byte> bytes)
    {
        var pairs = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            switch (bytes[index])
            {
                case 0x0D:
                    if (index + 1 >= bytes.Length || bytes[index + 1] != 0x0A)
                    {
                        return EditableLineEnding.Verbatim;
                    }

                    pairs++;
                    index++;
                    break;
                case 0x0A:
                    return EditableLineEnding.Verbatim;
            }
        }

        return pairs > 0 ? EditableLineEnding.Crlf : EditableLineEnding.Verbatim;
    }
}

/// <summary>Why a worktree file cannot be opened for editing.</summary>
public enum EditableFileRefusalKind
{
    /// <summary>Not a plain relative path inside the worktree (<c>..</c>, <c>.git</c>, absolute), or a parent folder
    /// that is not a folder (a file, a symlink or a junction).</summary>
    UnsafePath,

    /// <summary>The file or one of its parent folders does not exist.</summary>
    Missing,

    /// <summary>The path is a symlink or a junction; it is never followed.</summary>
    Symlink,

    /// <summary>Not a regular file (a folder, a device…).</summary>
    NotRegular,

    /// <summary>Bigger than the limit (<see cref="EditableFileRefusal.Size"/>).</summary>
    TooLarge,

    /// <summary>A NUL byte in the first 8000 bytes.</summary>
    Binary,

    /// <summary>Not valid UTF-8.</summary>
    NotUtf8,

    /// <summary>Any other failure to open, read or write the file (<see cref="EditableFileRefusal.Code"/>).</summary>
    Unreadable,

    /// <summary>A save: the file's bytes on disk are no longer the base (the loaded or last-saved bytes).</summary>
    Modified,

    /// <summary>A save: the file or one of its parent folders is gone; nothing is created.</summary>
    Deleted,
}

public sealed class EditableFileRefusal : Exception, IEquatable<EditableFileRefusal>
{
    public EditableFileRefusal(EditableFileRefusalKind kind, long size = 0, int code = 0)
        : base($"The file cannot be edited: {kind}.")
    {
        Kind = kind;
        Size = size;
        Code = code;
    }

    public EditableFileRefusalKind Kind { get; }

    /// <summary>The size in bytes for <see cref="EditableFileRefusalKind.TooLarge"/>, else 0.</summary>
    public long Size { get; }

    /// <summary>The error's HResult for <see cref="EditableFileRefusalKind.Unreadable"/>, else 0.</summary>
    public int Code { get; }

    public bool Equals(EditableFileRefusal? other) =>
        other is not null && Kind == other.Kind && Size == other.Size && Code == other.Code;

    public override bool Equals(object? obj) => Equals(obj as EditableFileRefusal);

    public override int GetHashCode() => HashCode.Combine(Kind, Size, Code);
}

public static class EditableFile
{
    /// <summary>The bytes at most this far in are checked for a NUL.</summary>
    internal const int BinaryProbe = 8000;

    /// <summary>
    /// Reads the worktree file <paramref name="path"/> (relative to <paramref name="cwd"/>) for editing:
    /// <c>Data</c> is the raw bytes read, the base for later compares. Nothing is created: a missing parent folder is
    /// <see cref="EditableFileRefusalKind.Missing"/>. No link is followed, the file's own or a parent folder's below
    /// <paramref name="cwd"/> (lstat, every reparse point a link unless Histq.Platform's reader says it names no other
    /// place); <paramref name="cwd"/> itself and its ancestors are not checked. Throws <see cref="EditableFileRefusal"/>.
    /// </summary>
    public static (byte[] Data, EditableText Text) Read(string cwd, string path, long limit)
    {
        string file;
        try
        {
            file = RepoPath.CheckedFolders(cwd, path, create: false);
        }
        catch (UndoError)
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.UnsafePath);
        }

        switch (RepoPath.Lstat(file))
        {
            case RepoPath.EntryKind.File:
                break;
            case RepoPath.EntryKind.Missing:
                throw new EditableFileRefusal(EditableFileRefusalKind.Missing);
            case RepoPath.EntryKind.Link:
                throw new EditableFileRefusal(EditableFileRefusalKind.Symlink);
            default:
                throw new EditableFileRefusal(EditableFileRefusalKind.NotRegular);
        }

        byte[] data;
        try
        {
            using var stream = new FileStream(
                file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            if (stream.Length > limit)
            {
                throw new EditableFileRefusal(EditableFileRefusalKind.TooLarge, stream.Length);
            }

            data = ReadAll(stream, limit);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.Missing);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.Unreadable, code: error.HResult);
        }

        if (data.AsSpan(0, Math.Min(data.Length, BinaryProbe)).Contains((byte)0))
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.Binary);
        }

        var text = EditableText.Decode(data) ?? throw new EditableFileRefusal(EditableFileRefusalKind.NotUtf8);
        return (data, text);
    }

    /// <summary>
    /// Saves <paramref name="text"/> (the edited text, LF line breaks) to the worktree file <paramref name="path"/>
    /// encoded as <paramref name="original"/> was read (<see cref="EditableText.Encode"/>: its BOM, CRLF or verbatim
    /// breaks), and returns the bytes written, the base for the next save. Never staged. With a
    /// <paramref name="baseBytes"/>, the file must still be exactly those bytes (else
    /// <see cref="EditableFileRefusalKind.Modified"/>); null (Keep Mine) overwrites whatever is there. A missing file or
    /// parent folder is <see cref="EditableFileRefusalKind.Deleted"/>, base or not, and nothing is created. Links and
    /// unsafe paths are refused as <see cref="Read"/> refuses them, checked before the temp file is made and again right
    /// before the replace: the bytes go to a new temp file in the file's folder, flushed to disk, which then replaces the
    /// file (File.Replace on Windows keeps its attributes and ACLs; elsewhere a rename, with the file's mode kept). On
    /// Windows the checks are also made on handles, so a folder swapped for a link (a junction, a symlink) by another
    /// process between a path check and the next step is caught: the temp file, once created and before any byte is
    /// written to it, and the file, opened right before the replace, must have the final path (GetFinalPathNameByHandle,
    /// links resolved, the file's own too) that <paramref name="path"/> has under the final path of
    /// <paramref name="cwd"/>, else <see cref="EditableFileRefusalKind.UnsafePath"/> (also when Windows cannot tell a
    /// final path: the save fails closed). The base, when given, is compared
    /// again after those checks, right before the replace. What stays open is the short span between the last of those
    /// checks and File.Replace, which works on paths again: a folder swapped there still redirects the replace, and an
    /// edit made there is overwritten. Elsewhere (the Mac's tests) only the path checks run. The temp file is removed on
    /// any failure. A NUL in the first <see cref="BinaryProbe"/> bytes written is
    /// <see cref="EditableFileRefusalKind.Binary"/>, as Read would refuse the result. Synchronous like <see cref="Read"/>: call it off the UI thread. Throws
    /// <see cref="EditableFileRefusal"/>; a failed write is <see cref="EditableFileRefusalKind.Unreadable"/>.
    /// </summary>
    public static byte[] Write(string cwd, string path, string text, EditableText original, byte[]? baseBytes)
    {
        var data = original.Encode(text);
        if (data.AsSpan(0, Math.Min(data.Length, BinaryProbe)).Contains((byte)0))
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.Binary);
        }

        var file = CheckedTarget(cwd, path);
        if (baseBytes is not null)
        {
            RequireBase(file, baseBytes);
        }

        var tempName = $".{Path.GetFileName(file)}.{Guid.NewGuid().ToString("D").ToUpperInvariant()}.tmp";
        var temp = Path.Combine(Path.GetDirectoryName(file)!, tempName);
        var parts = RepoPath.Parts(path, PathFlavor.Host);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (OperatingSystem.IsWindows())
                {
                    RequireFinalPath(stream.SafeFileHandle, cwd, [.. parts[..^1], tempName]);
                }

                stream.Write(data);
                stream.Flush(flushToDisk: true);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(stream.SafeFileHandle, File.GetUnixFileMode(file));
                }
            }

            CheckedTarget(cwd, path);
            if (OperatingSystem.IsWindows())
            {
                // Opened by .NET (long paths taken care of) and followed: a link swapped in for the file itself
                // resolves elsewhere and is refused too.
                using var target = File.OpenHandle(
                    file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                RequireFinalPath(target, cwd, parts);
            }

            if (baseBytes is not null)
            {
                RequireBase(file, baseBytes);
            }

            if (OperatingSystem.IsWindows())
            {
                File.Replace(temp, file, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temp, file, overwrite: true);
            }
        }
        catch (Exception error)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            if (error is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new EditableFileRefusal(EditableFileRefusalKind.Deleted);
            }

            if (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                throw new EditableFileRefusal(EditableFileRefusalKind.Unreadable, code: error.HResult);
            }

            throw;
        }

        return data;
    }

    /// <summary>The full path of <paramref name="path"/> for a save: <see cref="Read"/>'s path and link checks, a
    /// missing file or folder being <see cref="EditableFileRefusalKind.Deleted"/>.</summary>
    private static string CheckedTarget(string cwd, string path)
    {
        string file;
        try
        {
            file = RepoPath.CheckedFolders(cwd, path, create: false);
        }
        catch (UndoError)
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.UnsafePath);
        }

        return RepoPath.Lstat(file) switch
        {
            RepoPath.EntryKind.File => file,
            RepoPath.EntryKind.Missing => throw new EditableFileRefusal(EditableFileRefusalKind.Deleted),
            RepoPath.EntryKind.Link => throw new EditableFileRefusal(EditableFileRefusalKind.Symlink),
            _ => throw new EditableFileRefusal(EditableFileRefusalKind.NotRegular),
        };
    }

    /// <summary>
    /// <see cref="EditableFileRefusalKind.UnsafePath"/> unless the open <paramref name="handle"/>'s final path is
    /// <paramref name="parts"/> (the worktree path's components) under the final path of <paramref name="cwd"/> (which
    /// may itself be reached through a link), compared ignoring case as NTFS names are. Both are resolved by Windows from
    /// handles, so 8.3 names and a linked worktree compare as their long, real paths. Windows only.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void RequireFinalPath(SafeFileHandle handle, string cwd, string[] parts)
    {
        string root;
        using (var folder = WindowsFinalPath.OpenFolder(cwd))
        {
            root = WindowsFinalPath.Of(folder) ?? throw new EditableFileRefusal(EditableFileRefusalKind.UnsafePath);
        }

        var expected = root.TrimEnd('\\') + "\\" + string.Join('\\', parts);
        if (!string.Equals(WindowsFinalPath.Of(handle), expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.UnsafePath);
        }
    }

    /// <summary><see cref="EditableFileRefusalKind.Modified"/> unless <paramref name="file"/> is exactly
    /// <paramref name="baseBytes"/>; <see cref="EditableFileRefusalKind.Deleted"/> when it is gone.</summary>
    private static void RequireBase(string file, byte[] baseBytes)
    {
        bool same;
        try
        {
            using var stream = new FileStream(
                file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            // One byte more than the base, so a file that grew differs.
            var data = new byte[baseBytes.Length + 1];
            var count = stream.Length == baseBytes.Length ? stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false) : -1;
            same = count == baseBytes.Length && data.AsSpan(0, count).SequenceEqual(baseBytes);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.Deleted);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.Unreadable, code: error.HResult);
        }

        if (!same)
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.Modified);
        }
    }

    /// <summary>Every byte of <paramref name="stream"/> up to <paramref name="limit"/>; a file that grew past it since
    /// it was opened is <see cref="EditableFileRefusalKind.TooLarge"/>.</summary>
    private static byte[] ReadAll(FileStream stream, long limit)
    {
        using var data = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            data.Write(buffer, 0, count);
            if (data.Length > limit)
            {
                throw new EditableFileRefusal(EditableFileRefusalKind.TooLarge, data.Length);
            }
        }

        return data.ToArray();
    }
}

/// <summary>The Win32 calls behind a save's final path checks (<see cref="EditableFile.Write"/>).</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsFinalPath
{
    /// <summary>ERROR_FILE_NOT_FOUND.</summary>
    private const int FileNotFound = 2;

    /// <summary>ERROR_PATH_NOT_FOUND.</summary>
    private const int PathNotFound = 3;

    /// <summary>
    /// The folder <paramref name="path"/> (links followed) opened for its attributes only, with full sharing, through
    /// its <c>\\?\</c> form so a long path opens without the system's long path setting. A missing folder is
    /// <see cref="EditableFileRefusalKind.Deleted"/>, any other failure <see cref="EditableFileRefusalKind.Unreadable"/>.
    /// </summary>
    public static SafeFileHandle OpenFolder(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            full = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        }

        var handle = WindowsFileIdentity.CreateFileW(
            full, WindowsFileIdentity.FileReadAttributes, WindowsFileIdentity.ShareAll, IntPtr.Zero,
            WindowsFileIdentity.OpenExisting, WindowsFileIdentity.BackupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return handle;
        }

        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw error is FileNotFound or PathNotFound
            ? new EditableFileRefusal(EditableFileRefusalKind.Deleted)
            : new EditableFileRefusal(EditableFileRefusalKind.Unreadable, code: unchecked((int)0x80070000) | (error & 0xFFFF));
    }

    /// <summary>The final path of <paramref name="handle"/> (links resolved, normalized, in the <c>\\?\</c> form of a
    /// drive or share path); null when Windows cannot tell it.</summary>
    public static string? Of(SafeFileHandle handle)
    {
        var buffer = new char[260];
        // A second try with the length asked for; a path that keeps growing between the two is not told.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                return null;
            }

            if (length < buffer.Length)
            {
                return new string(buffer, 0, (int)length);
            }

            buffer = new char[length];
        }

        return null;
    }

    /// <summary>FILE_NAME_NORMALIZED | VOLUME_NAME_DOS with <paramref name="flags"/> 0.</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file, [Out] char[] path, uint length, uint flags);
}
