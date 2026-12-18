using System.Diagnostics;
using System.Security;
using Histq.Core;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.UI.Shell;

// Not Histq.Platform.System: that namespace would hide System for every System.-qualified name under Histq.Platform.
namespace Histq.Platform.SystemServices;

/// <summary>
/// The per-user <c>.histqws</c> file association (HKCU, no admin), written only by Velopack's install and update hooks
/// and removed by its uninstall hook, so a QA build or a folder run never owns the extension. Both calls are best-effort
/// and never throw: a hook that fails would fail the install.
/// </summary>
public static class FileAssociation
{
    /// <summary>Writes the association for <paramref name="exePath"/> and tells Explorer.</summary>
    public static void Register(string exePath)
    {
        try
        {
            using RegistryKey classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes", true);
            foreach (var (subKey, valueName, value) in CommandLine.AssociationEntries(exePath))
            {
                using RegistryKey key = classes.CreateSubKey(subKey, true);
                key.SetValue(valueName, value);
            }
            NotifyShell();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException
                                          or ArgumentException)
        {
            Trace.WriteLine($"Histq: file association not written: {error.Message}");
        }
    }

    /// <summary>
    /// Removes the association and tells Explorer. The extension's key goes only while it still points at Histq's
    /// ProgId: another app may have taken it over since, and its key is not ours to delete.
    /// </summary>
    public static void Unregister()
    {
        try
        {
            using RegistryKey? classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes", true);
            if (classes is null)
                return;
            classes.DeleteSubKeyTree(CommandLine.ProgId, false);
            using (RegistryKey? extension = classes.OpenSubKey(CommandLine.Extension))
            {
                if (extension?.GetValue(null) is not string current
                    || !string.Equals(current, CommandLine.ProgId, StringComparison.Ordinal))
                    return;
            }
            classes.DeleteSubKeyTree(CommandLine.Extension, false);
            NotifyShell();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.WriteLine($"Histq: file association not removed: {error.Message}");
        }
    }

    private static unsafe void NotifyShell() =>
        PInvoke.SHChangeNotify(SHCNE_ID.SHCNE_ASSOCCHANGED, SHCNF_FLAGS.SHCNF_IDLIST, null, null);
}
