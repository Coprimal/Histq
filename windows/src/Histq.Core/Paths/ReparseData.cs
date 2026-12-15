// The target of a Windows reparse point, read from its raw REPARSE_DATA_BUFFER (FSCTL_GET_REPARSE_POINT) instead of
// FileSystemInfo.LinkTarget: .NET drops the symlink's relative flag and cuts the first 4 characters off any absolute
// substitute name, so `\??\Global\UNC\server\share` reads as a relative `Global\UNC\server\share` and a raw
// `\Device\Mup\...` as `ice\Mup\...`. Only two shapes are taken as local links: a symlink flagged relative whose
// substitute name is a plain relative path, and a symlink or junction whose substitute name is a drive-absolute
// `\??\X:\...`. Every other link is refused. Pure, over bytes, so it is tested on any host; the bytes come from
// Histq.Platform (ReparsePoint.Read) through WorkspaceDisk.WindowsReparseReader.
using System.Buffers.Binary;
using System.Text;

namespace Histq.Core;

public static class ReparseData
{
    /// <summary>IO_REPARSE_TAG_SYMLINK.</summary>
    internal const uint SymlinkTag = 0xA000000C;

    /// <summary>IO_REPARSE_TAG_MOUNT_POINT (a junction, or a volume mount point).</summary>
    internal const uint MountPointTag = 0xA0000003;

    /// <summary>SYMLINK_FLAG_RELATIVE.</summary>
    internal const uint RelativeFlag = 1;

    /// <summary>
    /// What the reparse point in <paramref name="buffer"/> leads to: its target (a relative path, or a drive-absolute
    /// <c>X:\...</c>) for an accepted link; null for a reparse point that names no other place (a cloud file
    /// placeholder of the OneDrive kind, a deduplicated or a compressed file: the path itself is opened); and
    /// <see cref="WorkspaceDisk.RefusedLink"/> for anything else: another tag, <c>\??\UNC\</c>, <c>\??\Global\</c>,
    /// <c>\??\Volume{...}</c>, <c>\Device\...</c>, an empty or relative name that is not plain, or a buffer that does
    /// not hold what its header says.
    /// </summary>
    public static string? Target(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < 8)
        {
            return WorkspaceDisk.RefusedLink;
        }

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        if (IsPlainFile(tag))
        {
            return null;
        }

        var dataLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer[4..]);
        if (tag is not (SymlinkTag or MountPointTag) || 8 + dataLength > buffer.Length)
        {
            return WorkspaceDisk.RefusedLink;
        }

        var data = buffer.Slice(8, dataLength);
        var header = tag == SymlinkTag ? 12 : 8;
        if (data.Length < header)
        {
            return WorkspaceDisk.RefusedLink;
        }

        var offset = BinaryPrimitives.ReadUInt16LittleEndian(data);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        var relative = tag == SymlinkTag && (BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) & RelativeFlag) != 0;
        var names = data[header..];
        if (length == 0 || offset % 2 != 0 || length % 2 != 0 || offset + length > names.Length)
        {
            return WorkspaceDisk.RefusedLink;
        }

        var name = Encoding.Unicode.GetString(names.Slice(offset, length));
        if (name.Contains('\0', StringComparison.Ordinal))
        {
            return WorkspaceDisk.RefusedLink;
        }

        if (relative)
        {
            return name.Contains(':', StringComparison.Ordinal) || name[0] is '\\' or '/' ? WorkspaceDisk.RefusedLink : name;
        }

        // `\??\X:\...`: the drive-absolute form junctions and absolute symlinks store.
        return name.Length >= 7 && name.StartsWith(@"\??\", StringComparison.Ordinal) && char.IsAsciiLetter(name[4])
            && name[5] == ':' && name[6] == '\\'
            ? name[4..]
            : WorkspaceDisk.RefusedLink;
    }

    /// <summary>Tags that name no other place, so the path is opened as it is: the cloud files family
    /// (IO_REPARSE_TAG_CLOUD..CLOUD_F, OneDrive's placeholders), IO_REPARSE_TAG_DEDUP and IO_REPARSE_TAG_WOF.</summary>
    private static bool IsPlainFile(uint tag) =>
        (tag & 0xFFFF0FFF) == 0x9000001A || tag is 0x80000013 or 0x80000017;
}
