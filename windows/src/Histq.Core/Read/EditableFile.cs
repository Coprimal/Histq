// A file of the worktree in the editor: `EditableText` turns its bytes into the text that is edited and back, byte exact
// when unedited, and `EditableFile` reads and saves it through no link, with a typed `EditableFileRefusal`. All of it is
// the Rust core's (core/histq-core/src/editable.rs) but `EndingsKeepable`, which only RichEditBox needs: it stores every
// line break as CR.
using System.Text;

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
    public static EditableText? Decode(ReadOnlySpan<byte> data) =>
        NativeCore.Call("""{"editable.decode":{}}"""u8, data, static reply => From(reply, reply.Decode<Reply>()));

    /// <summary>The text of a reply to <c>editable.decode</c> or <c>editable.read</c>.</summary>
    internal static EditableText? From(CoreView view, Reply reply) =>
        reply.Text is [var start, var count]
            ? new EditableText(
                view.Text(start, count), reply.HasBom,
                reply.LineEnding == "crlf" ? EditableLineEnding.Crlf : EditableLineEnding.Verbatim)
            : null;

    /// <param name="Data">Only of <c>editable.read</c>.</param>
    internal sealed record Reply(int[]? Data, int[]? Text, bool HasBom, string LineEnding);

    /// <summary>
    /// The bytes to write for <paramref name="text"/>: a U+FEFF left at its start is dropped, the BOM put back when the
    /// file had one, and for <see cref="EditableLineEnding.Crlf"/> every line break written as CRLF (a pasted CRLF never
    /// doubles). A lone surrogate (never in decoded text) is written as U+FFFD.
    /// </summary>
    public byte[] Encode(string text) =>
        NativeCore.Call(
            CoreMessage.Request("editable.encode", new { HasBom, LineEnding = LineEndingName }).Json,
            Encoding.UTF8.GetBytes(text), static reply => reply.Bytes.ToArray());

    /// <summary>The core's name of <see cref="LineEnding"/>.</summary>
    internal string LineEndingName => LineEnding == EditableLineEnding.Crlf ? "crlf" : "verbatim";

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

    /// <summary>The error's HResult for <see cref="EditableFileRefusalKind.Unreadable"/> (the system's number off
    /// Windows), 0 when it is not known; else 0.</summary>
    public int Code { get; }

    public bool Equals(EditableFileRefusal? other) =>
        other is not null && Kind == other.Kind && Size == other.Size && Code == other.Code;

    public override bool Equals(object? obj) => Equals(obj as EditableFileRefusal);

    public override int GetHashCode() => HashCode.Combine(Kind, Size, Code);
}

public static class EditableFile
{
    /// <summary>
    /// Reads the worktree file <paramref name="path"/> (relative to <paramref name="cwd"/>) for editing. <c>Data</c> is
    /// the raw bytes, the base for later compares. Follows no link below <paramref name="cwd"/> and creates nothing.
    /// Synchronous: call it off the UI thread. Throws <see cref="EditableFileRefusal"/>.
    /// </summary>
    public static (byte[] Data, EditableText Text) Read(string cwd, string path, long limit)
    {
        RequireText(cwd, path);
        var request = CoreMessage.Request(
            "editable.read", new { cwd, path, pathRules = RepoPath.Rules(PathFlavor.Host), limit });
        try
        {
            return NativeCore.Call(request, static view =>
            {
                var reply = view.Decode<EditableText.Reply>();
                var (start, count) = (reply.Data![0], reply.Data[1]);
                return (view.Bytes.Slice(start, count).ToArray(), EditableText.From(view, reply)!);
            });
        }
        catch (CoreException error) when (error.Kind != "invalid_message")
        {
            throw Refusal(error);
        }
    }

    /// <summary>
    /// Saves <paramref name="text"/> (the edited text, LF line breaks) to the worktree file <paramref name="path"/>
    /// encoded as <paramref name="original"/> was read, and returns the bytes written, the base for the next save. Never
    /// staged. With a <paramref name="baseBytes"/>, the file must still be exactly those bytes (else
    /// <see cref="EditableFileRefusalKind.Modified"/>); null (Keep Mine) overwrites whatever is there. A missing file is
    /// <see cref="EditableFileRefusalKind.Deleted"/>, base or not. Follows links as little as <see cref="Read"/> and is
    /// as synchronous. Throws <see cref="EditableFileRefusal"/>; what a failure leaves on the disk is in histq_core.h.
    /// </summary>
    public static byte[] Write(string cwd, string path, string text, EditableText original, byte[]? baseBytes)
    {
        RequireText(cwd, path);
        // A dictionary, because a null must be sent.
        var request = CoreMessage.Request("editable.write", new Dictionary<string, object?>
        {
            ["cwd"] = cwd, ["path"] = path, ["path_rules"] = RepoPath.Rules(PathFlavor.Host),
            ["has_bom"] = original.HasBom, ["line_ending"] = original.LineEndingName, ["base"] = baseBytes?.Length,
        });
        var baseLength = baseBytes?.Length ?? 0;
        var bytes = new byte[baseLength + Encoding.UTF8.GetByteCount(text)];
        baseBytes?.CopyTo(bytes, 0);
        Encoding.UTF8.GetBytes(text, bytes.AsSpan(baseLength));
        try
        {
            return NativeCore.Call(request.Json, bytes, static reply => reply.Bytes.ToArray());
        }
        catch (CoreException error) when (error.Kind != "invalid_message")
        {
            throw Refusal(error);
        }
    }

    /// <summary>JSON cannot hold half a character, and no file git knows has such a name.</summary>
    private static void RequireText(string cwd, string path)
    {
        if (!RepoPath.IsText(cwd) || !RepoPath.IsText(path))
        {
            throw new EditableFileRefusal(EditableFileRefusalKind.UnsafePath);
        }
    }

    private static EditableFileRefusal Refusal(CoreException error) => error.Kind switch
    {
        "unsafe_path" => new(EditableFileRefusalKind.UnsafePath),
        "missing" => new(EditableFileRefusalKind.Missing),
        "symlink" => new(EditableFileRefusalKind.Symlink),
        "not_regular" => new(EditableFileRefusalKind.NotRegular),
        "too_large" => new(EditableFileRefusalKind.TooLarge, size: error.Fields<RefusalFields>().Size),
        "binary" => new(EditableFileRefusalKind.Binary),
        "not_utf8" => new(EditableFileRefusalKind.NotUtf8),
        "unreadable" => new(EditableFileRefusalKind.Unreadable, code: HResult(error.Fields<RefusalFields>().Code)),
        "modified" => new(EditableFileRefusalKind.Modified),
        "deleted" => new(EditableFileRefusalKind.Deleted),
        _ => new(EditableFileRefusalKind.Unreadable),
    };

    private sealed record RefusalFields(long Size, int Code);

    /// <summary>As .NET makes it of an error number of Windows.</summary>
    private static int HResult(int code) =>
        OperatingSystem.IsWindows() && code != 0 ? unchecked((int)0x80070000) | code : code;
}
