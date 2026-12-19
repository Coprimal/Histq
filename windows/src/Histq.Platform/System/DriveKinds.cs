using Windows.Win32;

// Not Histq.Platform.System: that namespace would hide System for every System.-qualified name under Histq.Platform.
namespace Histq.Platform.SystemServices;

/// <summary>What a drive letter is, for the terminal's shell resolver (a <c>pwsh.exe</c> is trusted only on a plain local disk).</summary>
public static class DriveKinds
{
    private const uint DriveFixed = 3;

    /// <summary>
    /// True for a fixed local disk: <c>GetDriveType</c> says fixed and the DOS device behind the letter is a real device
    /// (not <c>\??\...</c>, a <c>subst</c> or a junction-like alias, nor <c>\Device\Mup</c> / <c>\Device\LanmanRedirector</c>,
    /// a network share). False for a network, removable, CD, RAM or unknown drive, and when Windows cannot say.
    /// Windows only.
    /// </summary>
    public static bool IsPlainFixedDrive(char letter)
    {
        if (!OperatingSystem.IsWindows() || !char.IsAsciiLetter(letter)) return false;
        string root = $"{char.ToUpperInvariant(letter)}:";
        if (PInvoke.GetDriveType(root + @"\") != DriveFixed) return false;
        var target = new char[1024];
        uint length = PInvoke.QueryDosDevice(root, target.AsSpan());
        if (length == 0) return false;
        // A multi-string: the first entry is the current mapping.
        string device = new string(target, 0, (int)length).Split('\0')[0];
        return device.Length > 0 && !device.StartsWith(@"\??\", StringComparison.Ordinal)
            && !device.StartsWith(@"\Device\Mup", StringComparison.OrdinalIgnoreCase)
            && !device.StartsWith(@"\Device\LanmanRedirector", StringComparison.OrdinalIgnoreCase);
    }
}
