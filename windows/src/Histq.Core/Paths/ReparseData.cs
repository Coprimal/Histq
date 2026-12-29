// The target of a Windows reparse point, read from its raw REPARSE_DATA_BUFFER (FSCTL_GET_REPARSE_POINT) instead of
// FileSystemInfo.LinkTarget: .NET drops the symlink's relative flag and cuts the first 4 characters off any absolute
// substitute name, so `\??\Global\UNC\server\share` reads as a relative `Global\UNC\server\share` and a raw
// `\Device\Mup\...` as `ice\Mup\...`. Only two shapes are taken as local links: a symlink flagged relative whose
// substitute name is a plain relative path, and a symlink or junction whose substitute name is a drive-absolute
// `\??\X:\...`. Every other link is refused. The core reads it ("paths.reparse" of histq_core.h), over bytes, so it is
// tested on any host; the bytes come from Histq.Platform (ReparsePoint.Read) through WorkspaceDisk.WindowsReparseReader.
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
        var reply = NativeCore.Call("{\"paths.reparse\":{}}"u8, buffer, view => view.Decode<Reply>());
        return reply.Kind switch
        {
            "plain" => null,
            "link" => reply.Target,
            _ => WorkspaceDisk.RefusedLink,
        };
    }

    private sealed record Reply(string Kind, string? Target);
}
