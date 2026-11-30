using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Histq.Platform.IO;

/// <summary>
/// The raw reparse data of a reparse point (a symlink, a junction), read without following it: what Core's
/// <c>ReparseData.Target</c> parses, through <c>WorkspaceDisk.WindowsReparseReader</c>. The link itself is opened
/// (FILE_FLAG_OPEN_REPARSE_POINT) with no access rights and full sharing, so nothing it points to is reached.
/// </summary>
public static class ReparsePoint
{
    /// <summary>FSCTL_GET_REPARSE_POINT.</summary>
    private const uint GetReparsePoint = 0x000900A8;

    /// <summary>MAXIMUM_REPARSE_DATA_BUFFER_SIZE.</summary>
    private const int MaxBytes = 16 * 1024;

    /// <summary>The REPARSE_DATA_BUFFER of <paramref name="path"/>; null when it cannot be opened or read (it is not a
    /// reparse point, is gone, or is not accessible).</summary>
    public static unsafe byte[]? Read(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var handle = PInvoke.CreateFile(
            path, 0,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS,
            null);
        if (handle.IsInvalid)
            return null;

        var buffer = new byte[MaxBytes];
        uint returned;
        fixed (byte* output = buffer)
        {
            // The SafeHandle stays open (and referenced) until the using above ends.
            var raw = new HANDLE(handle.DangerousGetHandle());
            if (!PInvoke.DeviceIoControl(raw, GetReparsePoint, null, 0, output, MaxBytes, &returned, null))
                return null;
        }

        return buffer.AsSpan(0, (int)returned).ToArray();
    }
}
