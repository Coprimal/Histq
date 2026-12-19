// Security tests for reading a Windows link from its raw REPARSE_DATA_BUFFER (hand-built here, so they run on any
// host): only a relative symlink with a plain relative name and a symlink or junction to a drive-absolute `\??\X:\`
// path are taken; links to a share, a volume or a device, other link tags and broken buffers are refused, and the
// cloud files placeholders (OneDrive) are not links at all.
using System.Buffers.Binary;
using System.Text;

namespace Histq.Core.Tests;

public sealed class ReparseDataTests
{
    [Theory]
    [InlineData(@"..\other\repo", @"..\other\repo")]
    [InlineData("sub", "sub")]
    [InlineData(@"\??\C:\x", null)]
    [InlineData(@"\\server\share", null)]
    [InlineData("C:x", null)]
    [InlineData(@"\x", null)]
    public void RelativeSymlinkIsTakenOnlyWhenPlain(string name, string? expected) =>
        Assert.Equal(expected ?? WorkspaceDisk.RefusedLink, ReparseData.Target(Symlink(name, relative: true)));

    [Theory]
    [InlineData(@"\??\C:\repos\app", @"C:\repos\app")]
    [InlineData(@"\??\d:\", @"d:\")]
    [InlineData(@"\??\UNC\server\share", null)]
    [InlineData(@"\??\Global\UNC\server\share", null)]
    [InlineData(@"\??\Volume{0b5c1e2d-0000-0000-0000-100000000000}\x", null)]
    [InlineData(@"\Device\Mup\server\share", null)]
    [InlineData(@"\??\C:", null)]
    [InlineData(@"..\x", null)]
    public void AbsoluteSymlinkIsTakenOnlyWhenDriveAbsolute(string name, string? expected) =>
        Assert.Equal(expected ?? WorkspaceDisk.RefusedLink, ReparseData.Target(Symlink(name, relative: false)));

    [Theory]
    [InlineData(@"\??\C:\target\", @"C:\target\")]
    [InlineData(@"\??\Volume{0b5c1e2d-0000-0000-0000-100000000000}\", null)]
    [InlineData(@"\??\UNC\server\share", null)]
    public void JunctionIsTakenOnlyWhenDriveAbsolute(string name, string? expected) =>
        Assert.Equal(expected ?? WorkspaceDisk.RefusedLink, ReparseData.Target(Junction(name)));

    [Fact]
    public void BrokenBuffersAndOtherTagsAreRefused()
    {
        var symlink = Symlink(@"\??\C:\x", relative: false);
        Assert.Equal(WorkspaceDisk.RefusedLink, ReparseData.Target([]));
        Assert.Equal(WorkspaceDisk.RefusedLink, ReparseData.Target(symlink.AsSpan(0, 7)));
        Assert.Equal(WorkspaceDisk.RefusedLink, ReparseData.Target(symlink.AsSpan(0, symlink.Length - 2)));
        Assert.Equal(WorkspaceDisk.RefusedLink, ReparseData.Target(symlink.AsSpan(0, 18)));
        Assert.Equal(WorkspaceDisk.RefusedLink, ReparseData.Target(Symlink("", relative: true)));
        Assert.Equal(WorkspaceDisk.RefusedLink, ReparseData.Target(Symlink("a\0b", relative: true)));

        // A substitute name past the buffer.
        var lying = Symlink("abc", relative: true);
        BinaryPrimitives.WriteUInt16LittleEndian(lying.AsSpan(10), 200);
        Assert.Equal(WorkspaceDisk.RefusedLink, ReparseData.Target(lying));

        // Another tag (an AF_UNIX socket, a WCI link) with a well-formed body.
        var other = Symlink("abc", relative: true);
        BinaryPrimitives.WriteUInt32LittleEndian(other, 0x80000023);
        Assert.Equal(WorkspaceDisk.RefusedLink, ReparseData.Target(other));
        BinaryPrimitives.WriteUInt32LittleEndian(other, 0x90001018);
        Assert.Equal(WorkspaceDisk.RefusedLink, ReparseData.Target(other));
    }

    [Theory]
    [InlineData(0x9000001Au)]
    [InlineData(0x9000101Au)]
    [InlineData(0x9000F01Au)]
    [InlineData(0x80000013u)]
    [InlineData(0x80000017u)]
    public void CloudDedupAndCompressedFilesAreNotLinks(uint tag)
    {
        var buffer = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, tag);
        Assert.Null(ReparseData.Target(buffer));
    }

    /// <summary>A symlink's REPARSE_DATA_BUFFER with <paramref name="name"/> as substitute name and a print name.</summary>
    internal static byte[] Symlink(string name, bool relative) =>
        Buffer(ReparseData.SymlinkTag, name, relative ? ReparseData.RelativeFlag : 0u);

    /// <summary>A junction's (mount point's) REPARSE_DATA_BUFFER.</summary>
    internal static byte[] Junction(string name) => Buffer(ReparseData.MountPointTag, name, null);

    private static byte[] Buffer(uint tag, string name, uint? flags)
    {
        var substitute = Encoding.Unicode.GetBytes(name);
        var print = Encoding.Unicode.GetBytes("print");
        var header = flags is null ? 8 : 12;
        var dataLength = header + substitute.Length + print.Length;
        var buffer = new byte[8 + dataLength];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)dataLength);
        var data = buffer.AsSpan(8);
        BinaryPrimitives.WriteUInt16LittleEndian(data, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(data[2..], (ushort)substitute.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data[4..], (ushort)substitute.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data[6..], (ushort)print.Length);
        if (flags is { } value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data[8..], value);
        }

        substitute.CopyTo(data[header..]);
        print.CopyTo(data[(header + substitute.Length)..]);
        return buffer;
    }
}
